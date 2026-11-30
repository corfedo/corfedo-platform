using System.Globalization;
using Corfedo.Ai.Runs;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Tools;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Conversations;

/// <summary>
/// A thing a tool result returned: a repository, a file or directory at a revision, a finding by its repository and number, or an advisory by
/// its ID. A read also knows the file's line count.
/// </summary>
public sealed record EvidenceIdentity
{
    public required EvidenceKind Kind { get; init; }
    public long? RepositoryId { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public string? Advisory { get; init; }
    public long? FindingId { get; init; }
    public int? LineCount { get; init; }

    internal (EvidenceKind, long?, string?, string?, string?, long?) Key => (Kind, RepositoryId, Revision, Path, Advisory, FindingId);

    /// <summary>The thing a tool result's item returned.</summary>
    internal static EvidenceIdentity Of(ToolItem item) => new()
    {
        Kind = item.Kind switch
        {
            ToolItemKind.Source => EvidenceKind.Source,
            ToolItemKind.Directory => EvidenceKind.Directory,
            ToolItemKind.Advisory => EvidenceKind.Advisory,
            ToolItemKind.Finding => EvidenceKind.Finding,
            _ => EvidenceKind.Repository
        },
        RepositoryId = item.RepositoryId, Revision = item.Revision, Path = item.Path, Advisory = item.Advisory, FindingId = item.FindingId,
        LineCount = item.LineCount
    };
}

/// <summary>The evidence ordinals of a conversation, assigned for the executor's tool results and for the files scripts write.</summary>
internal static class EvidenceAssignment
{
    /// <summary>The citation key of an evidence ordinal.</summary>
    public static string Key(int ordinal) => "c" + ordinal.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Assigns the ordinals of a result's things in the run's conversation: a thing returned earlier in the conversation keeps its ordinal, a
    /// new thing gets the next one. Returns the ordinals in the order of <paramref name="items"/>, or null when the run is no longer open.
    /// Assignments of one conversation serialize on its row.
    /// </summary>
    public static async Task<IReadOnlyList<int>?> AssignAsync(CorfedoDbContext db, TimeSpan timeout, Guid tenant, Guid run,
        IReadOnlyList<EvidenceIdentity> items, CancellationToken cancellationToken)
    {
        await using var transaction = await RunTransitions.BeginAsync(db, timeout, cancellationToken);
        var locked = await db.Database.SqlQuery<LockedConversation>($"""
            SELECT c."ConversationId", c."LastEvidenceOrdinal" FROM ai.conversations c
            JOIN ai.runs r ON r."TenantId" = c."TenantId" AND r."ConversationId" = c."ConversationId"
            WHERE r."TenantId" = {tenant} AND r."Id" = {run} AND r."Outcome" IS NULL AND r."CancellationRequestedAt" IS NULL
            FOR UPDATE OF c
            """).ToListAsync(cancellationToken);
        if (locked.Count != 1) return null;
        var (conversation, last) = (locked[0].ConversationId, locked[0].LastEvidenceOrdinal);

        long[] repositories = [.. items.Where(x => x.RepositoryId is not null).Select(x => x.RepositoryId!.Value).Distinct()];
        string[] paths = [.. items.Where(x => x.Path is not null).Select(x => x.Path!).Distinct()];
        string[] advisories = [.. items.Where(x => x.Advisory is not null).Select(x => x.Advisory!).Distinct()];
        var known = (await db.ConversationEvidence.Where(x => x.TenantId == tenant && x.ConversationId == conversation
                && (x.RepositoryId != null && repositories.Contains(x.RepositoryId.Value) && (x.Path == null || paths.Contains(x.Path))
                    || x.Advisory != null && advisories.Contains(x.Advisory))).ToListAsync(cancellationToken))
            .ToDictionary(x => (x.Kind, x.RepositoryId, x.Revision, x.Path, x.Advisory, x.FindingId));
        List<int> ordinals = [];
        foreach (var item in items)
        {
            if (!known.TryGetValue(item.Key, out var evidence))
            {
                evidence = new()
                {
                    TenantId = tenant, ConversationId = conversation, Ordinal = ++last, Kind = item.Kind, RepositoryId = item.RepositoryId,
                    Revision = item.Revision, Path = item.Path, Advisory = item.Advisory, FindingId = item.FindingId
                };
                db.ConversationEvidence.Add(evidence);
                known.Add(item.Key, evidence);
            }
            evidence.LineCount ??= item.LineCount;
            ordinals.Add(evidence.Ordinal);
        }
        if (last != locked[0].LastEvidenceOrdinal)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.conversations SET "LastEvidenceOrdinal" = {last} WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}
                """, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ordinals;
    }

    private sealed class LockedConversation
    {
        public Guid ConversationId { get; set; }
        public int LastEvidenceOrdinal { get; set; }
    }
}
