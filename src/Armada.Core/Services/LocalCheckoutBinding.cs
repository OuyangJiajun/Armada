namespace Armada.Core.Services
{
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// An explicitly bound Admiral checkout owns its working files, index, branches and Git configuration.
    /// LocalPath points to its .git directory for ref queries only. New work belongs in separate Armada docks.
    /// </summary>
    public static class LocalCheckoutBinding
    {
        #region Public-Methods

        /// <summary>
        /// Whether the vessel records an absolute checkout path and its own .git directory. This checks the
        /// configuration even when the checkout has disappeared, so provisioning can never clone over it.
        /// </summary>
        /// <param name="vessel">Vessel to inspect.</param>
        /// <returns>True for an explicit Admiral checkout binding.</returns>
        public static bool IsConfigured(Vessel vessel)
        {
            if (vessel == null || String.IsNullOrWhiteSpace(vessel.WorkingDirectory) || String.IsNullOrWhiteSpace(vessel.LocalPath)
                || !Path.IsPathFullyQualified(vessel.WorkingDirectory) || !Path.IsPathFullyQualified(vessel.LocalPath)) return false;
            try
            {
                return SamePath(Path.Combine(vessel.WorkingDirectory, ".git"), vessel.LocalPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                return false;
            }
        }

        /// <summary>
        /// Whether a path names Git's own .git directory. Such a directory is never an Armada-owned bare clone,
        /// including when the rest of a vessel's checkout binding has been lost.
        /// </summary>
        /// <param name="path">Repository path.</param>
        /// <returns>True for a .git directory or file.</returns>
        public static bool IsAdminDirectory(string? path)
        {
            return !String.IsNullOrWhiteSpace(path)
                && String.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))), ".git", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Check that a local landing still runs in the recorded mission worktree of the bound repository.
        /// A missing dock, changed origin or replacement checkout cannot supply a substitute.
        /// </summary>
        /// <param name="service">Admiral Git service.</param>
        /// <param name="vessel">Current vessel binding.</param>
        /// <param name="dock">Local mission dock.</param>
        /// <param name="docksDirectory">Managed docks root.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>A task that completes when the dock has been verified.</returns>
        public static async Task ValidateDockAsync(IGitService service, Vessel vessel, Dock dock, string docksDirectory, CancellationToken token = default)
        {
            GitService git = await ValidateAsync(service, vessel, token).ConfigureAwait(false);
            if (String.IsNullOrEmpty(dock.RepositoryPath) || String.IsNullOrEmpty(dock.CheckoutPath) || String.IsNullOrEmpty(dock.WorktreePath)
                || !SamePath(vessel.LocalPath!, dock.RepositoryPath) || !SamePath(vessel.WorkingDirectory!, dock.CheckoutPath)
                || !ManagedPaths.CanRemoveLocalDock(dock, docksDirectory)
                || !await git.IsWorktreeRegisteredAsync(dock.RepositoryPath, dock.WorktreePath, token).ConfigureAwait(false)
                || await git.GetCurrentBranchAsync(dock.WorktreePath, token).ConfigureAwait(false) != dock.BranchName
                || String.Equals(dock.BranchName, vessel.DefaultBranch, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Landing needs the original isolated mission worktree and branch. Restore the dock or its checkout binding.");
        }

        #endregion

        #region Internal-Methods

        internal static async Task<GitService> ValidateAsync(IGitService service, Vessel vessel, CancellationToken token)
        {
            if (service is not GitService git || git.CommandsExecutor != null)
                throw new InvalidOperationException("A bound Admiral checkout requires the local Git service.");
            if (!IsConfigured(vessel) || !Directory.Exists(vessel.WorkingDirectory) || !Directory.Exists(vessel.LocalPath)
                || new DirectoryInfo(vessel.LocalPath!).LinkTarget != null)
                throw new InvalidOperationException("The bound checkout is missing or does not have its own .git directory. Reconnect the original checkout.");

            string checkout = vessel.WorkingDirectory!;
            string identity = await git.Processes.RunGitAsync(checkout, token, "rev-parse", "--show-toplevel", "--absolute-git-dir",
                "--path-format=absolute", "--git-common-dir", "--is-bare-repository", "HEAD").ConfigureAwait(false);
            string[] paths = identity.TrimEnd('\r', '\n').Replace("\r\n", "\n").Split('\n');
            if (paths.Length != 5 || paths[3] != "false" || !GitRevisionNames.IsFullCommitId(paths[4]) || !PathCanonicalizer.AreEquivalent(paths[0], checkout)
                || !PathCanonicalizer.AreEquivalent(paths[1], vessel.LocalPath!) || !PathCanonicalizer.AreEquivalent(paths[2], vessel.LocalPath!))
                throw new InvalidOperationException("The bound directory must be the primary working checkout of this repository.");

            string origin = await git.Processes.RunGitAsync(checkout, token, "remote", "get-url", "--all", "origin").ConfigureAwait(false);
            string push = await git.Processes.RunGitAsync(checkout, token, "remote", "get-url", "--push", "--all", "origin").ConfigureAwait(false);
            if (origin.TrimEnd('\r', '\n').Contains('\n') || push.TrimEnd('\r', '\n').Contains('\n')
                || !GitRemoteUrl.SameRepository(origin, vessel.RepoUrl) || !GitRemoteUrl.SameRepository(push, vessel.RepoUrl))
                throw new InvalidOperationException("The checkout's origin must fetch from and push to the vessel's repository.");
            return git;
        }

        internal static void RequireNewDockPath(string checkout, string docksDirectory, string worktreePath)
        {
            string target = PathCanonicalizer.Canonicalize(worktreePath);
            if (!PathContainment.IsInside(PathCanonicalizer.Canonicalize(docksDirectory), target)
                || PathContainment.IsInside(PathCanonicalizer.Canonicalize(checkout), target, true)
                || Directory.Exists(worktreePath) || File.Exists(worktreePath))
                throw new InvalidOperationException("A bound checkout requires a new worktree under Armada's docks directory and outside the checkout.");
        }

        internal static async Task<string> FetchTipAsync(GitService git, string checkout, string branch, CancellationToken token)
        {
            RequireBranch(branch);
            string remote = "refs/remotes/origin/" + branch;
            // Ignore the developer's refspec, pruning and submodule preferences. Neither a missing branch nor a failed
            // fetch is permission to fall back to the last cached ref. Keep the primary checkout's FETCH_HEAD intact.
            await git.Processes.RunGitAsync(checkout, token, "fetch", "--no-tags", "--no-prune", "--no-recurse-submodules",
                "--no-write-fetch-head", "--refmap=", "origin", "+refs/heads/" + branch + ":" + remote).ConfigureAwait(false);
            return await git.ResolveCommitShaAsync(checkout, remote, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The fetched origin/" + branch + " has no usable commit.");
        }

        internal static async Task<string> AddWorktreeAsync(IGitService service, Vessel vessel, string docksDirectory, string worktreePath,
            string branch, string? baseBranch, bool resume, CancellationToken token)
        {
            GitService git = await ValidateAsync(service, vessel, token).ConfigureAwait(false);
            string checkout = vessel.WorkingDirectory!;
            RequireNewDockPath(checkout, docksDirectory, worktreePath);
            RequireBranch(branch);
            if (String.Equals(branch, vessel.DefaultBranch, StringComparison.OrdinalIgnoreCase)
                || String.Equals(branch, baseBranch, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A mission needs a separate branch from its base and the vessel default.");

            string commit = await FetchTipAsync(git, checkout, vessel.DefaultBranch, token).ConfigureAwait(false);
            if (resume && await git.BranchExistsAsync(checkout, branch, token).ConfigureAwait(false))
            {
                // A previous dock owns this branch. Reattach without changing its tip or upstream.
                commit = await git.ResolveCommitShaAsync(checkout, "refs/heads/" + branch, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The prior mission branch has no usable commit.");
                await git.Processes.RunGitAsync(checkout, token, "worktree", "add", worktreePath, branch).ConfigureAwait(false);
                return commit;
            }

            if (resume)
            {
                // Another host may have produced this stage. The default branch cannot replace that work.
                commit = await FetchTipAsync(git, checkout, branch, token).ConfigureAwait(false);
            }
            else if (!String.IsNullOrWhiteSpace(baseBranch) && baseBranch != vessel.DefaultBranch)
            {
                // Hierarchy children start from their parent's work, including an unpublished local parent.
                RequireBranch(baseBranch);
                commit = await git.ResolveCommitShaAsync(checkout, "refs/heads/" + baseBranch, token).ConfigureAwait(false)
                    ?? await FetchTipAsync(git, checkout, baseBranch, token).ConfigureAwait(false);
            }

            // -b (never -B) refuses an unrelated existing branch even if it appeared during the fetch.
            await git.Processes.RunGitAsync(checkout, token, "worktree", "add", "--no-track", "-b", branch, worktreePath, commit).ConfigureAwait(false);
            return commit;
        }

        internal static bool SamePath(string first, string second)
        {
            return String.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        #endregion

        #region Private-Methods

        private static void RequireBranch(string branch)
        {
            if (!GitRevisionNames.IsSafeBranchName(branch) || String.Equals(branch, "HEAD", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Invalid branch name for a bound checkout.");
        }

        #endregion
    }
}
