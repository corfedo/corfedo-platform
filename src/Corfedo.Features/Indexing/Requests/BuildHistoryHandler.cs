using System.Data;
using System.Globalization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Indexing.Requests;

/// <summary>
/// The repository's builds by descending generation: every request advances the desired generation, so it orders builds by request and
/// serves as the cursor. Attempts give each build's start, end, failure and artifact size.
/// </summary>
public sealed class ListIndexBuildsHandler(CorfedoDbContext db, OperationAccess access) : IOperationHandler<ListIndexBuildsRequest, ListIndexBuildsResponse>
{
    private const int DiagnosticLimit = 20;

    public async ValueTask<ListIndexBuildsResponse> Handle(ListIndexBuildsRequest request, CancellationToken cancellationToken)
    {
        var before = request.Cursor is { } cursor ? ReadCursor(cursor) : long.MaxValue;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var page = await db.IndexBuilds.AsNoTracking().Where(x => x.RepositoryId == request.RepositoryId && x.Generation < before)
            .OrderByDescending(x => x.Generation).Take(request.Limit + 1).ToArrayAsync(cancellationToken);
        var builds = page.Take(request.Limit).ToArray();
        var ids = builds.Select(x => x.BuildId).ToArray();
        var attempts = (await db.IndexBuildAttempts.AsNoTracking().Where(x => ids.Contains(x.BuildId))
            .Select(x => new { x.BuildId, x.AttemptNumber, x.State, x.AssignedAt, x.CompletedAt, x.FailureKind, x.CompletionOutcomeKind })
            .ToArrayAsync(cancellationToken)).ToLookup(x => x.BuildId);
        var accepted = attempts.SelectMany(x => x).Where(x => x.State == IndexAttemptState.Accepted).Select(x => new { x.BuildId, x.AttemptNumber }).ToArray();
        var acceptedIds = accepted.Select(x => x.BuildId).ToArray();
        var sizes = (await db.IndexArtifacts.AsNoTracking().Where(x => acceptedIds.Contains(x.BuildId))
            .Select(x => new { x.BuildId, x.AttemptNumber, x.SizeBytes }).ToArrayAsync(cancellationToken))
            .Where(x => accepted.Contains(new { x.BuildId, x.AttemptNumber })).GroupBy(x => x.BuildId).ToDictionary(x => x.Key, x => x.Sum(y => y.SizeBytes));
        var serving = await db.RepositoryPublications.AsNoTracking().Where(x => x.RepositoryId == request.RepositoryId)
            .Select(x => x.ServingBuildId).SingleOrDefaultAsync(cancellationToken);
        var members = builds.Select(x => x.RequestedBy).OfType<Guid>().Distinct().ToArray();
        var memberNames = await db.Memberships.AsNoTracking().Where(x => members.Contains(x.ActorId)).ToDictionaryAsync(x => x.ActorId, x => x.DisplayName, cancellationToken);
        var rules = builds.Select(x => x.DiscoveryRuleId).OfType<Guid>().Distinct().ToArray();
        var ruleNames = await db.DiscoveryRules.AsNoTracking().Where(x => rules.Contains(x.RuleId)).ToDictionaryAsync(x => x.RuleId, x => x.Name, cancellationToken);
        var connections = builds.Select(x => x.ForgeConnectionId).OfType<Guid>().Distinct().ToArray();
        var connectionNames = await db.ForgeConnections.AsNoTracking().Where(x => connections.Contains(x.ForgeConnectionId))
            .ToDictionaryAsync(x => x.ForgeConnectionId, x => x.Name, cancellationToken);
        var diagnosticsReadable = access.Repository.Permissions.HasFlag(RepositoryPermissions.AdministrationRead);
        var failedIds = builds.Where(x => x.State == IndexBuildState.Failed).Select(x => x.BuildId).ToArray();
        var payloads = diagnosticsReadable && failedIds.Length > 0
            ? await db.IndexBuildAttempts.AsNoTracking().Where(x => failedIds.Contains(x.BuildId) && x.State == IndexAttemptState.Failed)
                .Select(x => new { x.BuildId, x.AttemptNumber, x.CompletionPayload }).ToArrayAsync(cancellationToken)
            : [];
        var entries = builds.Select(build =>
        {
            var tried = attempts[build.BuildId].OrderBy(x => x.AttemptNumber).ToArray();
            var last = tried.LastOrDefault();
            var finished = build.State is IndexBuildState.Accepted or IndexBuildState.Failed;
            var failure = build.State == IndexBuildState.Failed && last is not null ? Reason(last.State, last.FailureKind) : null;
            var payload = payloads.Where(x => x.BuildId == build.BuildId).MaxBy(x => x.AttemptNumber)?.CompletionPayload;
            return new IndexBuildEntry
            {
                BuildId = build.BuildId, Origin = (BuildOrigin)build.Origin, RequestedBy = build.RequestedBy,
                RequestedByName = build.RequestedBy is { } member ? memberNames.GetValueOrDefault(member) : null,
                RuleId = build.DiscoveryRuleId, RuleName = build.DiscoveryRuleId is { } rule ? ruleNames.GetValueOrDefault(rule) : null,
                ForgeConnectionId = build.ForgeConnectionId,
                ConnectionName = build.ForgeConnectionId is { } connection ? connectionNames.GetValueOrDefault(connection) : null,
                RefSelector = build.RefSelector, PinnedCommit = build.PinnedCommit, Status = (BuildStatus)build.State,
                Published = serving == build.BuildId, RequestedAt = build.RequestedAt, StartedAt = tried.Select(x => x.AssignedAt).Min(),
                FinishedAt = finished ? last?.CompletedAt : null, ArtifactBytes = sizes.TryGetValue(build.BuildId, out var size) ? size : null,
                Attempts = build.AttemptsUsed, Failure = failure,
                Diagnostics = payload is null ? [] : Array.AsReadOnly(BuildFailure.Parser.ParseFrom(payload).Diagnostics.Take(DiagnosticLimit)
                    .Select(x => new BuildDiagnostic { Code = x.Code, Message = x.Message, Path = x.HasPath ? x.Path : null }).ToArray())
            };
        }).ToArray();
        return new()
        {
            Builds = Array.AsReadOnly(entries),
            NextCursor = page.Length > request.Limit ? builds[^1].Generation.ToString(CultureInfo.InvariantCulture) : null
        };
    }

    private static BuildFailureReason? Reason(IndexAttemptState state, int? kind) => state switch
    {
        IndexAttemptState.Expired => BuildFailureReason.TimedOut,
        IndexAttemptState.Rejected => BuildFailureReason.InvalidOutput,
        // A reservation ends revoked when the forge refuses clone access.
        IndexAttemptState.Revoked => BuildFailureReason.SourceAccess,
        IndexAttemptState.Failed => (BuildFailureKind?)kind switch
        {
            BuildFailureKind.Fetch => BuildFailureReason.Fetch,
            BuildFailureKind.Extraction => BuildFailureReason.Extraction,
            BuildFailureKind.Storage => BuildFailureReason.Storage,
            BuildFailureKind.Cancelled => BuildFailureReason.Cancelled,
            BuildFailureKind.ResourceLimit => BuildFailureReason.ResourceLimit,
            _ => BuildFailureReason.Internal,
        },
        _ => null,
    };

    private static long ReadCursor(string cursor) =>
        long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var generation) && generation > 0
            ? generation : throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
}
