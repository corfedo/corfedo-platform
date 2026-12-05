using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Indexing;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Indexing.Rebuilds;

/// <summary>
/// Counts the workspace's active repositories with a serving build by the first state that applies: <c>Current</c> (the serving build has the
/// current inputs), <c>Paused</c> (indexing disabled, no eligible connection, or no live indexer has the memory the repository's settings
/// need, counting only live indexers at the output revision its build runs at), <c>Failed</c> (the desired build failed at the current inputs)
/// and <c>Pending</c>. A desired build that matches the current inputs runs at its own output revision, which a newer release may have set
/// above the target; any other build is requested at the target.
/// </summary>
public sealed class GetBuildInputProgressHandler(CorfedoDbContext db, ICurrentActor invocation, RepositoryOptions repositories,
    EngineIndexingOptions options, EngineArtifactStorageOptions artifacts) : IOperationHandler<GetBuildInputProgressRequest, GetBuildInputProgressResponse>
{
    public async ValueTask<GetBuildInputProgressResponse> Handle(GetBuildInputProgressRequest request, CancellationToken cancellationToken)
    {
        var workspace = await BuildInputs.WorkspaceAsync(db, repositories, invocation.TenantId, cancellationToken);
        // The largest build memory of the live indexers at each output revision.
        var memory = (await InputRebuildAdmission.LiveIndexersAtAnyRevisionAsync(db, artifacts, cancellationToken))
            .GroupBy(x => x.OutputRevision).Select(x => (Revision: x.Key, Memory: x.Max(n => n.MaximumBuildMemoryBytes))).ToArray();
        var counts = await db.Database.SqlQueryRaw<Counts>(Query, new NpgsqlParameter("tenant", invocation.TenantId),
            new NpgsqlParameter("workspace", workspace.Hash), new NpgsqlParameter("policy", BuildInputs.PolicyHash),
            new NpgsqlParameter("policyRevision", BuildInputs.PolicyRevision),
            new NpgsqlParameter("format", EngineCompatibility.BuildArtifactFormat), new NpgsqlParameter("revision", options.OutputRevision),
            new NpgsqlParameter("revisions", memory.Select(x => x.Revision).ToArray()),
            new NpgsqlParameter("memories", memory.Select(x => x.Memory).ToArray())).SingleAsync(cancellationToken);
        return new() { Current = counts.Current, Paused = counts.Paused, Failed = counts.Failed, Pending = counts.Pending,
            Total = counts.Current + counts.Paused + counts.Failed + counts.Pending };
    }

    private sealed record Counts
    {
        public int Current { get; init; }
        public int Paused { get; init; }
        public int Failed { get; init; }
        public int Pending { get; init; }
    }

    private static string Matches(string build) => $"""
        {build}."SettingsHash" = c."SettingsHash" AND {build}."WorkspaceInputsHash" = @workspace
            AND ({build}."PolicyRevision" > @policyRevision OR {build}."PolicyRevision" = @policyRevision AND {build}."PolicyHash" = @policy)
            AND {build}."RepositoryName" = r."CurrentName" AND {build}."ArtifactFormat" = @format AND {build}."OutputRevision" >= @revision
        """;

    // The connection condition is the claim's. Without a live indexer at the build's output revision the repository is paused.
    private static readonly string Query = $"""
        SELECT count(*) FILTER (WHERE "State" = 0)::int AS "Current", count(*) FILTER (WHERE "State" = 1)::int AS "Paused",
            count(*) FILTER (WHERE "State" = 2)::int AS "Failed", count(*) FILTER (WHERE "State" = 3)::int AS "Pending"
        FROM (
            SELECT CASE
                WHEN {Matches("s")} THEN 0
                WHEN NOT r."IndexingEnabled" OR (c."Settings" ->> 'MaxPartitionBytes')::numeric > COALESCE((SELECT i."Memory"
                        FROM unnest(@revisions::int[], @memories::numeric[]) AS i("Revision", "Memory")
                        WHERE i."Revision" = CASE WHEN {Matches("d")} THEN d."OutputRevision" ELSE @revision END), -1)
                    OR NOT EXISTS (SELECT 1 FROM catalog.repository_connections l
                        JOIN catalog.forge_connections f ON f."TenantId" = l."TenantId" AND f."ForgeConnectionId" = l."ForgeConnectionId"
                        WHERE l."TenantId" = r."TenantId" AND l."RepositoryId" = r."RepositoryId" AND l."Eligible" AND f."Enabled"
                            AND f."Provider" = r."Provider" AND f."ForgeOrigin" = r."ForgeOrigin") THEN 1
                WHEN d."State" = {(int)IndexBuildState.Failed} AND {Matches("d")} THEN 2
                ELSE 3 END AS "State"
            FROM catalog.repositories r
            JOIN serving.repository_publications p ON p."TenantId" = r."TenantId" AND p."RepositoryId" = r."RepositoryId"
            JOIN indexing.builds s ON s."BuildId" = p."ServingBuildId"
            JOIN catalog.index_configuration c ON c."TenantId" = r."TenantId" AND c."RepositoryId" = r."RepositoryId"
            LEFT JOIN indexing.builds d ON d."TenantId" = r."TenantId" AND d."RepositoryId" = r."RepositoryId" AND d."Generation" = r."DesiredGeneration"
            WHERE r."TenantId" = @tenant AND r."Lifecycle" = {(int)RepositoryLifecycle.Active}) states
        """;
}
