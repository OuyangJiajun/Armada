namespace Armada.Server
{
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Server.Ask;
    using Armada.Server.Mcp.Tools;
    using Host = Armada.Core.Models.Harbor;

    /// <summary>Inspects the actual checkout on each eligible host and binds existing repositories on request.</summary>
    internal sealed class VesselCheckoutService
    {
        private readonly DatabaseDriver _Database;
        private readonly HarborConnectionManager _Connections;
        private readonly HarborDockClient _Docks;
        private readonly VesselHostResolver? _Hosts;
        private readonly HarborCheckoutDirectory? _Directory;
        private readonly SemaphoreSlim _BindLock = new SemaphoreSlim(1, 1);

        internal VesselCheckoutService(DatabaseDriver database, HarborConnectionManager connections,
            VesselHostResolver? hosts = null, HarborCheckoutDirectory? directory = null)
        {
            _Database = database;
            _Connections = connections;
            _Docks = new HarborDockClient(connections) { ResolveTimeoutMs = 12000 };
            _Hosts = hosts;
            _Directory = directory;
        }

        internal async Task<object?> InspectAsync(AuthContext caller, string id, bool checkRemote, CancellationToken token = default)
        {
            if (!caller.IsAuthenticated || caller.MissionId != null) throw new UnauthorizedAccessException();
            if (caller.AskThreadId != null) await AskReadScope.RequireOwnerAsync(_Database, caller, token).ConfigureAwait(false);
            Vessel? vessel = await McpCallerScope.ReadVesselAsync(_Database, caller, id).ConfigureAwait(false);
            if (vessel == null || String.IsNullOrEmpty(vessel.TenantId)) return null;

            // Session tokens deliberately contain no admin flags. Verify the thread owner's current role
            // only for this fixed read. Never promote the session or pass an administrator token to a worker.
            bool tenantReader = caller.IsAdmin || caller.IsTenantAdmin;
            if (caller.AskThreadId != null)
            {
                if (caller.TenantId != vessel.TenantId || caller.UserId != vessel.UserId) return null;
                UserMaster? owner = await _Database.Users.ReadAsync(vessel.TenantId, caller.UserId!, token).ConfigureAwait(false);
                if (owner == null || !owner.Active) throw new UnauthorizedAccessException();
                tenantReader = owner.IsAdmin || owner.IsTenantAdmin;
            }

            bool canBind = CanBind(caller);
            List<Captain> captains = tenantReader
                ? await _Database.Captains.EnumerateAsync(vessel.TenantId, token).ConfigureAwait(false)
                : await _Database.Captains.EnumerateAsync(vessel.TenantId, caller.UserId!, token).ConfigureAwait(false);
            List<Host> harbors = await _Database.Harbors.EnumerateAsync(vessel.TenantId, token).ConfigureAwait(false);
            List<VesselCheckoutHost> hosts = new List<VesselCheckoutHost> { Describe(null, captains, canBind) };
            foreach (Host harbor in harbors.OrderBy(h => h.Name).ThenBy(h => h.Id))
            {
                if (harbor.TenantId != vessel.TenantId || (!tenantReader && harbor.UserId != caller.UserId)) continue;
                hosts.Add(Describe(harbor, captains, canBind));
            }

            // Preserve healthy results when one host is slow. Stay below the dashboard's 60 second deadline.
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            await Parallel.ForEachAsync(hosts, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = token },
                async (host, ct) =>
                {
                    try
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        await CheckAsync(vessel, host, checkRemote, deadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        host.Ready = false;
                        host.Message = "The check timed out. Retry when the host and network are available.";
                    }
                }).ConfigureAwait(false);
            return new { vesselId = vessel.Id, defaultBranch = vessel.DefaultBranch, canBind, hosts };
        }

        internal async Task<VesselCheckoutHost?> BindAsync(AuthContext caller, string id, VesselCheckoutRequest request, CancellationToken token = default)
        {
            if (!CanBind(caller)) throw new UnauthorizedAccessException();
            string path = (request.Path ?? String.Empty).Trim();
            if (!IsLocalPath(path)) throw new ArgumentException("Enter an absolute checkout path on the selected host.");
            if (request.HarborId != null && String.IsNullOrWhiteSpace(request.HarborId)) throw new ArgumentException("Invalid Harbor identifier.");
            await _BindLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                Vessel? vessel = await McpCallerScope.ReadVesselAsync(_Database, caller, id).ConfigureAwait(false);
                if (vessel == null || String.IsNullOrEmpty(vessel.TenantId)) return null;
                Host? harbor = null;
                if (request.HarborId != null)
                {
                    harbor = await _Database.Harbors.ReadAsync(vessel.TenantId, request.HarborId, token).ConfigureAwait(false);
                    if (harbor == null || harbor.TenantId != vessel.TenantId) return null;
                }
                else if (!Path.IsPathFullyQualified(path) || !Directory.Exists(Path.Combine(path, ".git"))
                    || new DirectoryInfo(Path.Combine(path, ".git")).LinkTarget != null)
                    throw new ArgumentException("Select a primary checkout with its own .git directory on the Admiral.");

                List<Captain> captains = await _Database.Captains.EnumerateAsync(vessel.TenantId, token).ConfigureAwait(false);
                VesselCheckoutHost host = Describe(harbor, captains, true);
                if (!host.CanBind) throw new InvalidOperationException("Reconnect the host or update its Worker before binding.");
                host.Path = path;
                await ReadGitAsync(vessel, host, false, token).ConfigureAwait(false);
                List<Dock> docks = await _Database.Docks.EnumerateByVesselAsync(vessel.TenantId, id, token).ConfigureAwait(false);
                if (docks.Any(d => d.HarborId == request.HarborId && (d.Active || d.State != DockStateEnum.Available)))
                    throw new InvalidOperationException("Reclaim this host's existing mission docks before changing the checkout.");

                if (harbor == null)
                {
                    Vessel? latest = await _Database.Vessels.ReadAsync(vessel.TenantId, id, token).ConfigureAwait(false);
                    if (latest == null || latest.LastUpdateUtc != vessel.LastUpdateUtc || latest.RepoUrl != vessel.RepoUrl)
                        throw new InvalidOperationException("The project changed. Refresh it before binding.");
                    latest.WorkingDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    latest.LocalPath = Path.Combine(latest.WorkingDirectory, ".git");
                    latest.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Vessels.UpdateAsync(latest, token).ConfigureAwait(false);
                    host.Path = latest.WorkingDirectory;
                }
                else
                {
                    HarborDockResult? saved = await _Docks.BindAsync(harbor.Id, vessel, path, token).ConfigureAwait(false);
                    if (saved?.Success != true || !saved.RequireFreshOrigin || saved.Source != HarborRepositorySourceEnum.Mapped
                        || String.IsNullOrWhiteSpace(saved.CheckoutPath) || !SamePath(saved.CheckoutPath, path))
                        throw new InvalidOperationException("The Worker did not confirm the binding. Refresh the directories and check the Worker log.");
                    _Directory?.Forget(harbor.Id, vessel.Id);
                }
                _Hosts?.Forget(id);
                host.Source = "Mapped";
                host.Ready = true;
                return host;
            }
            finally
            {
                _BindLock.Release();
            }
        }

        private static bool CanBind(AuthContext caller)
        {
            return caller.IsAuthenticated && caller.MissionId == null && caller.AskThreadId == null
                && (caller.IsAdmin || caller.IsTenantAdmin);
        }

        private VesselCheckoutHost Describe(Host? harbor, List<Captain> captains, bool canBind)
        {
            bool connected = harbor == null || (harbor.Enabled && _Connections.IsConnected(harbor.Id));
            bool supported = harbor == null || harbor.Capabilities.Any(c => c.Name == HarborProtocol.CheckoutBindingCapability && c.Available);
            return new VesselCheckoutHost
            {
                HarborId = harbor?.Id,
                HostName = harbor?.Name ?? Environment.MachineName,
                CaptainNames = captains.Where(c => c.Active && c.LaunchHarborId == harbor?.Id).Select(c => c.Name).Order().ToList(),
                Connected = connected,
                CanBind = canBind && supported && connected,
                Message = !connected ? "Host offline or disabled." : !supported ? "Update the Worker to enable binding." : null
            };
        }

        private async Task CheckAsync(Vessel vessel, VesselCheckoutHost host, bool checkRemote, CancellationToken token)
        {
            if (!host.Connected)
            {
                host.Source = "Offline";
                return;
            }

            try
            {
                bool explicitBinding;
                if (host.HarborId == null)
                {
                    host.Path = vessel.WorkingDirectory;
                    explicitBinding = LocalCheckoutBinding.IsConfigured(vessel);
                    host.Source = explicitBinding ? "Mapped" : "Unbound";
                }
                else
                {
                    HarborDockResult? result = await _Docks.ResolveAsync(host.HarborId, vessel, token).ConfigureAwait(false);
                    if (result == null || (!result.Success && result.Source != HarborRepositorySourceEnum.None))
                        throw new InvalidOperationException();
                    host.Path = result.CheckoutPath;
                    explicitBinding = result.Success && result.Source == HarborRepositorySourceEnum.Mapped && result.RequireFreshOrigin;
                    host.Source = result.Source == HarborRepositorySourceEnum.None ? "Unbound" : result.Source.ToString();
                }

                if (String.IsNullOrWhiteSpace(host.Path))
                {
                    host.Message ??= host.Source == "Clone" ? "Would use a separate clone. Bind the existing checkout first."
                        : "No checkout resolved. Check the path or bind an existing repository.";
                    return;
                }

                await ReadGitAsync(vessel, host, checkRemote, token).ConfigureAwait(false);
                host.Ready = explicitBinding;
                if (!explicitBinding) host.Message ??= "Bind this checkout to require a fresh origin before launch.";
                else if (host.RemoteChecked && host.RemoteHead != host.Head)
                    host.Message = "Local HEAD differs. New mission worktrees use the fetched remote base. The primary checkout stays unchanged.";
            }
            catch (ArgumentException ex)
            {
                host.Message = ex.Message;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                host.Source = "Error";
                host.Message = "Could not inspect this checkout. Check the host connection, repository and Git installation.";
            }
        }

        private async Task ReadGitAsync(Vessel vessel, VesselCheckoutHost host, bool checkRemote, CancellationToken token)
        {
            if (host.Path == null || !IsLocalPath(host.Path)) throw new ArgumentException("Select an absolute local checkout root.");
            IHostCommandExecutor executor = host.HarborId == null ? new LocalHostCommandExecutor()
                : new RemoteHostCommandExecutor(_Connections, host.HarborId);

            async Task<string> GitAsync(string failure, params string[] args)
            {
                HostCommandResult result;
                try
                {
                    HostCommandRequest command = new HostCommandRequest
                    {
                        Executable = "git",
                        Arguments = new List<string>(args),
                        WorkingDirectory = host.Path,
                        TimeoutMs = host.RemoteChecked ? 18000 : 6000
                    };
                    result = await executor.RunAsync(command, token).ConfigureAwait(false);
                    // Only retry timed-out reads. Never repeat an authentication failure or a binding operation.
                    if (result.TimedOut && checkRemote && !token.IsCancellationRequested)
                        result = await executor.RunAsync(command, token).ConfigureAwait(false);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    throw new ArgumentException(failure);
                }
                if (!result.Success) throw new ArgumentException(result.TimedOut ? "Timed out. " + failure : failure);
                return result.StandardOutput.TrimEnd('\r', '\n').Replace("\r\n", "\n");
            }

            const string selectRoot = "Select the root of a primary Git checkout with at least one commit.";
            string[] details = (await GitAsync(selectRoot, "rev-parse", "--show-toplevel", "--absolute-git-dir",
                "--path-format=absolute", "--git-common-dir", "--is-bare-repository", "HEAD", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Split('\n');
            if (details.Length != 6 || details[3] != "false" || !SamePath(details[0], host.Path)
                || !SamePath(details[1], details[0] + "/.git") || !SamePath(details[2], details[1]) || !GitRevisionNames.IsFullCommitId(details[4]))
                throw new ArgumentException(selectRoot);

            const string mismatch = "The fetch or push URL of origin does not match this project.";
            string fetch = await GitAsync(mismatch, "remote", "get-url", "--all", "origin").ConfigureAwait(false);
            string push = await GitAsync(mismatch, "remote", "get-url", "--push", "--all", "origin").ConfigureAwait(false);
            if (fetch.Contains('\n') || push.Contains('\n') || !GitRemoteUrl.SameRepository(fetch, vessel.RepoUrl)
                || !GitRemoteUrl.SameRepository(push, vessel.RepoUrl)) throw new ArgumentException(mismatch);
            host.Head = details[4];
            host.Branch = details[5];
            if (!checkRemote) return;
            string branchRef = "refs/heads/" + vessel.DefaultBranch;
            if (!GitRevisionNames.IsSafeBranchName(vessel.DefaultBranch)) throw new ArgumentException("Invalid default branch.");
            host.RemoteChecked = true;
            const string inaccessible = "Cannot read the default branch. Check Git access, network and branch name on this host.";
            string line = await GitAsync(inaccessible, "ls-remote", "--exit-code", "origin", branchRef).ConfigureAwait(false);
            string[] pair = line.Split('\t');
            if (pair.Length != 2 || pair[1] != branchRef || !GitRevisionNames.IsFullCommitId(pair[0])) throw new ArgumentException(inaccessible);
            host.RemoteHead = pair[0];
        }

        // Paths may come from another OS. Never interpret a Harbor path in the Admiral's filesystem.
        private static bool IsLocalPath(string path)
        {
            if (path.Length < 2 || path.Length > 4096 || path.Any(Char.IsControl)) return false;
            string p = path.Replace('\\', '/');
            if (p.StartsWith("//", StringComparison.Ordinal) || p.Split('/').Any(c => c == "." || c == "..")) return false;
            return path[0] == '/' || (p.Length > 3 && Char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '/');
        }

        private static bool SamePath(string actual, string expected)
        {
            if (actual.StartsWith('/')) return actual.TrimEnd('/') == expected.TrimEnd('/');
            return String.Equals(actual.Replace('\\', '/').TrimEnd('/'), expected.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        }
    }
}
