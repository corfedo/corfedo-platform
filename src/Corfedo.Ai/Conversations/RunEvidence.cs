using System.Globalization;
using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Conversations;

/// <summary>
/// The evidence of runs as readers show it. Repositories the caller can read now are named canonically, like tool results; others have no
/// name.
/// </summary>
internal static class RunEvidence
{
    /// <summary>Each thing a run's tools returned or its answer cited, in ordinal order per run.</summary>
    public static async Task<ILookup<Guid, AiConversationEvidence>> ReadAsync(CorfedoDbContext db, IApplicationAccess access, IReadOnlyCollection<Guid> runs,
        CancellationToken cancellationToken)
    {
        var returned = await db.EvidenceOccurrences.AsNoTracking().Where(x => runs.Contains(x.RunId)).Select(x => new { x.RunId, x.ConversationId, x.Ordinal })
            .Distinct().ToListAsync(cancellationToken);
        var cited = await db.EvidenceCitations.AsNoTracking().Where(x => runs.Contains(x.RunId)).Select(x => new { x.RunId, x.ConversationId, x.Ordinal })
            .Distinct().ToListAsync(cancellationToken);
        var shown = returned.Concat(cited).Distinct().OrderBy(x => x.Ordinal).ToArray();
        var (evidence, names) = await ThingsAsync(db, access, [.. shown.Select(x => (x.ConversationId, x.Ordinal))], cancellationToken);
        return shown.ToLookup(x => x.RunId, x => Read(evidence[(x.ConversationId, x.Ordinal)], names));
    }

    /// <summary>Each thing a run's answer cited, in ordinal order per run.</summary>
    public static async Task<ILookup<Guid, AiConversationEvidence>> CitedAsync(CorfedoDbContext db, IApplicationAccess access, IReadOnlyCollection<Guid> runs,
        CancellationToken cancellationToken)
    {
        var cited = await db.EvidenceCitations.AsNoTracking().Where(x => runs.Contains(x.RunId)).Select(x => new { x.RunId, x.ConversationId, x.Ordinal })
            .Distinct().ToListAsync(cancellationToken);
        var (evidence, names) = await ThingsAsync(db, access, [.. cited.Select(x => (x.ConversationId, x.Ordinal))], cancellationToken);
        return cited.OrderBy(x => x.Ordinal).ToLookup(x => x.RunId, x => Read(evidence[(x.ConversationId, x.Ordinal)], names));
    }

    private static AiConversationEvidence Read(ConversationEvidence item, Dictionary<long, string> names) => new()
    {
        Key = Key(item), Kind = (AiContextReferenceKind)item.Kind, RepositoryId = item.RepositoryId, RepositoryName = Name(item, names),
        Revision = item.Revision, Path = item.Path, AdvisoryId = item.Advisory, FindingId = item.FindingId
    };

    private static string? Name(ConversationEvidence item, Dictionary<long, string> names) =>
        item.RepositoryId is { } repository ? names.GetValueOrDefault(repository) : null;

    /// <summary>The things one tool call of a run returned in rank order, with its occurrences and the run's citations of them.</summary>
    public static async Task<IReadOnlyList<AiRunEvidence>> ReadAsync(CorfedoDbContext db, IApplicationAccess access, Guid run, Guid tool,
        CancellationToken cancellationToken)
    {
        var occurrences = await db.EvidenceOccurrences.AsNoTracking().Where(x => x.RunId == run && x.ToolInvocationId == tool).OrderBy(x => x.Rank)
            .ToListAsync(cancellationToken);
        var citations = await db.EvidenceCitations.AsNoTracking().Where(x => x.RunId == run).OrderBy(x => x.Number).ToListAsync(cancellationToken);
        var (evidence, names) = await ThingsAsync(db, access, [.. occurrences.Select(x => (x.ConversationId, x.Ordinal))], cancellationToken);
        return [.. occurrences.Select(x =>
        {
            var item = evidence[(x.ConversationId, x.Ordinal)];
            var cited = citations.Where(c => c.Ordinal == x.Ordinal).ToArray();
            return new AiRunEvidence
            {
                Key = Key(item), Kind = (AiContextReferenceKind)item.Kind, RepositoryId = item.RepositoryId, RepositoryName = Name(item, names),
                Revision = item.Revision, Path = item.Path, AdvisoryId = item.Advisory, FindingId = item.FindingId, LineCount = item.LineCount,
                Occurrences = [new() { ToolInvocationId = x.ToolInvocationId, Rank = x.Rank, Lines = [.. x.Lines.Select(l => new AiLineRange { Start = l.Start, End = l.End })] }],
                Cited = cited.Length > 0,
                CitedLines = [.. cited.Where(c => c.StartLine is not null).Select(c => new AiLineRange { Start = c.StartLine!.Value, End = c.EndLine!.Value })]
            };
        })];
    }

    private static string Key(ConversationEvidence item) => "c" + item.Ordinal.ToString(CultureInfo.InvariantCulture);

    private static async Task<(Dictionary<(Guid, int), ConversationEvidence> Evidence, Dictionary<long, string> Names)> ThingsAsync(CorfedoDbContext db,
        IApplicationAccess access, IReadOnlyCollection<(Guid ConversationId, int Ordinal)> things, CancellationToken cancellationToken)
    {
        Guid[] conversations = [.. things.Select(x => x.ConversationId).Distinct()];
        int[] ordinals = [.. things.Select(x => x.Ordinal).Distinct()];
        var evidence = (await db.ConversationEvidence.AsNoTracking().Where(x => conversations.Contains(x.ConversationId) && ordinals.Contains(x.Ordinal))
            .ToListAsync(cancellationToken)).ToDictionary(x => (x.ConversationId, x.Ordinal));
        long[] repositoryIds = [.. evidence.Values.Where(x => x.RepositoryId is not null).Select(x => x.RepositoryId!.Value).Distinct()];
        var readable = await access.Repositories(RepositoryPermissions.CodeRead).Where(x => repositoryIds.Contains(x.RepositoryId))
            .Select(x => x.RepositoryId).ToArrayAsync(cancellationToken);
        return (evidence, await CanonicalNames.ReadAsync(db, readable, cancellationToken));
    }
}
