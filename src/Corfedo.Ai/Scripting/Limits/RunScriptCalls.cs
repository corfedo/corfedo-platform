using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Scripting.Limits;

/// <summary>
/// A run's script calls across its scripts and instances, counted on the run: a script reserves its allowance before it starts and gives
/// back what it did not use when it ends, so scripts running at once never exceed the run's limit. The allowance of a script interrupted by
/// a process failure stays counted.
/// </summary>
internal static class RunScriptCalls
{
    /// <summary>Reserves up to <paramref name="wanted"/> of the run's remaining script calls; returns how many, 0 when none are left.</summary>
    public static async Task<int> ReserveAsync(CorfedoDbContext db, Guid tenant, Guid run, int wanted, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<int>($"""
            UPDATE ai.runs AS r SET "ScriptCallsUsed" = r."ScriptCallsUsed" + g."Granted"
            FROM (SELECT "Id", LEAST({wanted}, "ScriptCallsPerRun" - "ScriptCallsUsed") AS "Granted" FROM ai.runs
                WHERE "TenantId" = {tenant} AND "Id" = {run} FOR UPDATE) AS g
            WHERE r."Id" = g."Id"
            RETURNING g."Granted" AS "Value"
            """).ToListAsync(cancellationToken)).SingleOrDefault();

    public static Task ReleaseAsync(CorfedoDbContext db, Guid tenant, Guid run, int unused, CancellationToken cancellationToken) =>
        unused <= 0 ? Task.CompletedTask : db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.runs SET "ScriptCallsUsed" = "ScriptCallsUsed" - {unused}
            WHERE "TenantId" = {tenant} AND "Id" = {run} AND "ScriptCallsUsed" >= {unused}
            """, cancellationToken);
}
