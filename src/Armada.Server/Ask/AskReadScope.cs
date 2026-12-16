namespace Armada.Server.Ask
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Models;

    /// <summary>Confirms the identity of a thread-scoped reader. Each tool still checks its own resources.</summary>
    internal static class AskReadScope
    {
        internal static async Task RequireOwnerAsync(DatabaseDriver database, AuthContext caller, CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(database);
            ArgumentNullException.ThrowIfNull(caller);
            if (!caller.IsAuthenticated || caller.MissionId != null || String.IsNullOrWhiteSpace(caller.AskThreadId)
                || String.IsNullOrWhiteSpace(caller.TenantId) || String.IsNullOrWhiteSpace(caller.UserId)
                || await database.AskThreads.ReadAsync(caller.TenantId, caller.UserId, caller.AskThreadId, token).ConfigureAwait(false) == null)
                throw new UnauthorizedAccessException("This read requires the authenticated owner of the Ask conversation.");
        }
    }
}
