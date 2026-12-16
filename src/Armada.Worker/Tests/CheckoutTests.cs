namespace Armada.Worker.Tests
{
    using Armada.Core.Harbor;
    using Armada.Core.Services;
    using Armada.Harbor;
    using SyslogLogging;

    /// <summary>Runs with a temporary Git remote, without contacting a real project or starting an agent.</summary>
    internal static class CheckoutTests
    {
        internal static async Task RunAsync(string home)
        {
            static void Check(bool ok, string failure)
            {
                if (!ok) throw new InvalidOperationException(failure);
            }

            LocalHostCommandExecutor executor = new LocalHostCommandExecutor();
            async Task<string> GitAsync(string directory, params string[] args)
            {
                HostCommandResult result = await executor.RunAsync(new HostCommandRequest
                {
                    Executable = "git",
                    WorkingDirectory = directory,
                    Arguments = new List<string>(args),
                    TimeoutMs = 10000
                }).ConfigureAwait(false);
                Check(result.Success, result.StandardError);
                return result.StandardOutput.Trim();
            }

            string checkout = Path.Combine(home, "existing project");
            string remote = Path.Combine(home, "remote.git");
            string config = Path.Combine(home, "worker-test.json");
            await GitAsync(home, "init", "--bare", "--initial-branch=main", remote);
            await GitAsync(home, "init", "--initial-branch=main", checkout);
            await GitAsync(checkout, "-c", "user.name=test", "-c", "user.email=user@example.invalid", "commit", "--allow-empty", "-m", "base");
            await GitAsync(checkout, "remote", "add", "origin", remote);
            await GitAsync(checkout, "push", "origin", "main");
            string head = await GitAsync(checkout, "rev-parse", "HEAD");
            string localFile = Path.Combine(checkout, "uncommitted");
            await File.WriteAllTextAsync(localFile, "keep");
            await GitAsync(checkout, "add", "uncommitted");

            await File.WriteAllTextAsync(config, """{"HarborId":"test","Extension":"keep","Repositories":[{"Vessel":"other","Path":"unrelated"}]}""");
            HarborAppSettings settings = HarborAppSettings.TryLoadFile(config, out _) ?? throw new InvalidOperationException();
            settings.DocksDirectory = Path.Combine(home, "test-docks");
            settings.ReposDirectory = Path.Combine(home, "test-repos");
            HarborDockManager manager = new HarborDockManager(settings.BuildDockSettings, new LoggingModule());
            HarborDockRequest request = new HarborDockRequest
            {
                RequestId = "bind1", Operation = HarborDockOperationEnum.Bind, VesselId = "vsl_test",
                VesselName = "project", CheckoutPath = checkout, RepoUrl = remote, DefaultBranch = "main"
            };
            Check(!(await manager.HandleAsync(request)).Success, "No write on an unmanaged Harbor");
            manager.SaveCheckout = new WorkerCheckoutStore(settings, config).Save;
            request.RepoUrl = remote + ".wrong";
            Check(!(await manager.HandleAsync(request)).Success && settings.Repositories.Count == 1, "Wrong origin accepted");
            request.RepoUrl = remote;
            for (int i = 0; i < 2; i++)
            {
                HarborDockResult bound = await manager.HandleAsync(request);
                Check(bound.Success && bound.RequireFreshOrigin, "Worker bind failed " + bound.Message);
            }
            HarborAppSettings stored = HarborAppSettings.TryLoadFile(config, out _) ?? throw new InvalidOperationException();
            Check(stored.Repositories.Count == 2 && stored.Repositories[0].Path == checkout && stored.Repositories[0].RequireFreshOrigin
                && stored.Repositories[1].Vessel == "other" && File.ReadAllText(config).Contains("Extension"), "Settings preservation");
            request.Operation = HarborDockOperationEnum.Resolve;
            HarborDockResult resolve = await manager.HandleAsync(request);
            Check(resolve.RequireFreshOrigin && resolve.Source == HarborRepositorySourceEnum.Mapped && resolve.CheckoutPath == checkout, "Live binding");
            request.Operation = HarborDockOperationEnum.Provision;
            request.RequireFreshOrigin = true;
            request.DockName = "task1";
            request.BranchName = "test-task";
            request.VesselId = "unbound";
            Check(!(await manager.HandleAsync(request)).Success, "Unbound host cloned");
            request.VesselId = "vsl_test";
            HarborDockResult created = await manager.HandleAsync(request);
            Check(created.Success && created.HeadCommit == head && created.CheckoutPath == checkout
                && !File.Exists(Path.Combine(created.WorktreePath!, "uncommitted")), "Isolated worktree " + created.Message);
            request.Operation = HarborDockOperationEnum.Reclaim;
            request.WorktreePath = created.WorktreePath;
            request.RepositoryPath = created.RepositoryPath;
            Check((await manager.HandleAsync(request)).Success && !Directory.Exists(created.WorktreePath), "Failed to reclaim mission");
            request.Operation = HarborDockOperationEnum.Provision;
            request.DockName = "task2";
            request.BranchName = "next-task";
            await GitAsync(checkout, "remote", "set-url", "origin", remote + ".missing");
            Check(!(await manager.HandleAsync(request)).Success, "Origin drift");
            request.RepoUrl = remote + ".missing";
            Check(!(await manager.HandleAsync(request)).Success, "Stale base used after failed fetch");
            Check(await GitAsync(checkout, "rev-parse", "HEAD") == head && await GitAsync(checkout, "status", "--porcelain") == "A  uncommitted"
                && await File.ReadAllTextAsync(localFile) == "keep", "Primary checkout changed");
            Console.WriteLine("Worker bind, persistence, hot reload, worktree, origin mismatch and offline checks OK");
        }
    }
}
