namespace Armada.Core.Services
{
    using System;
    using System.IO;
    using Armada.Core.Models;

    /// <summary>
    /// Guards recursive deletes of host directories: Armada removes a vessel's bare repository or dock directory only
    /// when it lies strictly inside the directory Armada manages for it (Settings.ReposDirectory or
    /// Settings.DocksDirectory). A vessel's LocalPath and Name are caller-controlled, so without this guard deleting a
    /// vessel could delete any directory the Admiral process can write.
    /// </summary>
    public static class ManagedPaths
    {
        #region Public-Methods

        /// <summary>
        /// Whether the server may remove this dock from its own file system. A path supplied by another host,
        /// a primary checkout and Git's administrative directories are never local cleanup targets.
        /// </summary>
        /// <param name="dock">Dock being removed.</param>
        /// <param name="root">Admiral docks directory.</param>
        /// <returns>True for a separate managed local worktree.</returns>
        public static bool CanRemoveLocalDock(Dock dock, string? root)
        {
            return String.IsNullOrWhiteSpace(dock.HarborId) && CanRemoveDirectory(dock.WorktreePath, root, dock.CheckoutPath);
        }

        /// <summary>
        /// Check that a cleanup target belongs to Armada and leaves the developer's checkout and Git data intact.
        /// </summary>
        /// <param name="path">Cleanup target.</param>
        /// <param name="root">Managed root directory.</param>
        /// <param name="checkout">Primary checkout, if known.</param>
        /// <returns>True for a separate managed directory.</returns>
        public static bool CanRemoveDirectory(string? path, string? root, string? checkout)
        {
            if (!IsStrictlyUnder(path, root)) return false;
            try
            {
                string target = PathCanonicalizer.Canonicalize(path!);
                if (!PathContainment.IsInside(PathCanonicalizer.Canonicalize(root!), target)
                    || Directory.Exists(Path.Combine(target, ".git"))
                    || target.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }).Contains(".git", StringComparer.OrdinalIgnoreCase)) return false;
                if (String.IsNullOrWhiteSpace(checkout)) return true;
                string primary = PathCanonicalizer.Canonicalize(checkout);
                return !PathContainment.IsInside(primary, target, true) && !PathContainment.IsInside(target, primary, true);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Whether <paramref name="path"/> resolves to a location strictly inside <paramref name="root"/> (not the root
        /// itself), after normalizing both and resolving a symbolic link at the path itself.
        /// </summary>
        /// <param name="path">Candidate path.</param>
        /// <param name="root">Managed root directory.</param>
        /// <returns>True when the path is inside the root.</returns>
        public static bool IsStrictlyUnder(string? path, string? root)
        {
            if (String.IsNullOrWhiteSpace(path) || String.IsNullOrWhiteSpace(root)) return false;
            try
            {
                string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

                DirectoryInfo info = new DirectoryInfo(fullPath);
                if (info.Exists && info.LinkTarget != null) return false;

                return PathContainment.IsInside(fullRoot, fullPath);
            }
            catch (Exception)
            {
                return false;
            }
        }

        #endregion
    }
}
