using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Prompts;

internal static class RunDefinitions
{
    /// <summary>
    /// Inserts a prompt or tool definition unless the tenant has it and holds a key share lock on it until the transaction ends, so the purge of
    /// unreferenced definitions (<see cref="Conversations.PurgeConversationHandler"/>) skips it while the run's reference is uncommitted. A
    /// definition purged in between is inserted again.
    /// </summary>
    public static async Task StoreAsync(CorfedoDbContext db, FormattableString insert, FormattableString lockRow, CancellationToken cancellationToken)
    {
        do await db.Database.ExecuteSqlAsync(insert, cancellationToken);
        while ((await db.Database.SqlQuery<int>(lockRow).ToListAsync(cancellationToken)).Count == 0);
    }
}
