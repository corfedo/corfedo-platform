using System.Data;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Repositories;

/// <summary>
/// Coverage of the serving build's dependency projection, with reference classes counted per population, ecosystem and
/// class. Counts are rows, not distinct packages.
/// </summary>
public sealed class GetDependencyCoverageHandler(CorfedoDbContext db, ICurrentActor actor)
    : IOperationHandler<GetDependencyCoverageRequest, GetDependencyCoverageResponse>
{
    private sealed record ClassCount
    {
        public int Population { get; init; }
        public int Ecosystem { get; init; }
        public int Class { get; init; }
        public long Rows { get; init; }
    }

    private sealed record ServingState
    {
        public Guid? BuildId { get; init; }
        public int State { get; init; }
        public string? Error { get; init; }
    }

    private static readonly string StateSql = $"""
        SELECT p."ServingBuildId" AS "BuildId", {DependencyStates.State} AS "State", v."Error"
        FROM catalog.repositories r
        {DependencyStates.Joins}
        WHERE r."TenantId" = @tenant AND r."RepositoryId" = @repository
        """;

    public async ValueTask<GetDependencyCoverageResponse> Handle(GetDependencyCoverageRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var serving = await db.Database.SqlQueryRaw<ServingState>(StateSql, new NpgsqlParameter<Guid>("tenant", actor.TenantId),
            new NpgsqlParameter<long>("repository", request.RepositoryId)).SingleAsync(cancellationToken);
        var state = (DependencyCoverageState)serving.State;
        if (state != DependencyCoverageState.Scanned) return new() { State = state, BuildId = serving.BuildId, Error = serving.Error };
        var build = serving.BuildId!.Value;

        var files = await db.DependencyFiles.AsNoTracking().Where(x => x.BuildId == build).OrderBy(x => x.FileOrdinal).ToArrayAsync(cancellationToken);
        var issues = files.Where(x => x.Outcome != Evidence.DependencyFileOutcome.Parsed)
            .Select(x => new DependencyFileIssue { Path = x.Path, Outcome = (DependencyFileOutcome)x.Outcome, Code = x.Code }).ToArray();
        var links = DependencyReads.GoLinks(files);
        int[] manifests = [.. files.Where(x => x.Kind == Evidence.DependencyFileKind.Manifest).Select(x => x.FileOrdinal)];
        int[] modFiles = [.. links.Select(x => x.ModFile)], sumFiles = [.. links.Select(x => x.SumFile)];
        int[] checksumFiles = [.. files.Where(x => x.Format == Evidence.DependencyFormats.GoSum).Select(x => x.FileOrdinal)];
        var tenant = actor.TenantId;

        // Raw SQL bypasses the tenant query filters, so every table is also restricted by TenantId. Local applies first, then
        // the class order; a declared go.mod requirement has a recorded hash through a go-module-h1 row of the go.sum beside it.
        var classes = await db.Database.SqlQuery<ClassCount>($"""
            WITH go AS (SELECT * FROM unnest({modFiles}, {sumFiles}) AS g("ModFile", "SumFile")),
            evidence AS (
                SELECT {(int)DependencyPopulation.Installed} AS "Population", p."Ecosystem", p."SourceKind", p."ReferenceKind",
                    EXISTS (SELECT 1 FROM intelligence.dependency_hashes h
                        WHERE h."TenantId" = {tenant} AND h."BuildId" = {build} AND h."PackageOrdinal" = p."PackageOrdinal") AS "Hashed"
                FROM intelligence.dependency_packages p
                WHERE p."TenantId" = {tenant} AND p."BuildId" = {build}
                UNION ALL
                SELECT {(int)DependencyPopulation.Declared}, r."Ecosystem", r."SourceKind", r."ReferenceKind",
                    EXISTS (SELECT 1 FROM intelligence.dependency_hashes h
                        WHERE h."TenantId" = {tenant} AND h."BuildId" = {build} AND h."RequirementOrdinal" = r."RequirementOrdinal")
                    OR EXISTS (SELECT 1 FROM go JOIN intelligence.dependency_hashes h
                            ON h."TenantId" = {tenant} AND h."BuildId" = {build} AND h."FileOrdinal" = go."SumFile"
                        WHERE go."ModFile" = r."FileOrdinal" AND h."Kind" = {(short)Evidence.DependencyHashKind.GoModuleH1}
                            AND h."Name" = r."Name" AND h."Version" = r."Constraint")
                FROM intelligence.dependency_requirements r
                WHERE r."TenantId" = {tenant} AND r."BuildId" = {build} AND r."FromPackageOrdinal" IS NULL AND r."FileOrdinal" = ANY({manifests}))
            SELECT "Population", "Ecosystem", "Class", count(*) AS "Rows"
            FROM (SELECT "Population", "Ecosystem", CASE
                    WHEN "SourceKind" = {(short)Evidence.DependencySourceKind.Local} THEN {(int)DependencyReferenceClass.Local}
                    WHEN "ReferenceKind" = {(short)Evidence.DependencyReferenceKind.Commit} THEN {(int)DependencyReferenceClass.Commit}
                    WHEN "ReferenceKind" = {(short)Evidence.DependencyReferenceKind.Digest} THEN {(int)DependencyReferenceClass.Digest}
                    WHEN "ReferenceKind" = {(short)Evidence.DependencyReferenceKind.Version} AND "Hashed" THEN {(int)DependencyReferenceClass.ExactVersionWithRecordedHash}
                    WHEN "ReferenceKind" = {(short)Evidence.DependencyReferenceKind.Version} THEN {(int)DependencyReferenceClass.ExactVersion}
                    WHEN "ReferenceKind" = {(short)Evidence.DependencyReferenceKind.Location} AND "SourceKind" = {(short)Evidence.DependencySourceKind.Url} AND "Hashed"
                        THEN {(int)DependencyReferenceClass.LocationWithRecordedHash}
                    WHEN "ReferenceKind" = {(short)Evidence.DependencyReferenceKind.Location} AND "SourceKind" = {(short)Evidence.DependencySourceKind.Url}
                        THEN {(int)DependencyReferenceClass.Location}
                    WHEN "ReferenceKind" IN ({(short)Evidence.DependencyReferenceKind.Symbolic}, {(short)Evidence.DependencyReferenceKind.Range})
                        THEN {(int)DependencyReferenceClass.Movable}
                    ELSE {(int)DependencyReferenceClass.Unclassified} END AS "Class"
                FROM evidence) c
            GROUP BY "Population", "Ecosystem", "Class"
            ORDER BY "Population", "Ecosystem", "Class"
            """).ToArrayAsync(cancellationToken);
        // A go.sum row is linked when a declared, non-local requirement of the go.mod beside it names its module and version.
        var unlinked = await db.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM intelligence.dependency_hashes h
            WHERE h."TenantId" = {tenant} AND h."BuildId" = {build} AND h."FileOrdinal" = ANY({checksumFiles})
                AND NOT EXISTS (SELECT 1 FROM unnest({modFiles}, {sumFiles}) AS g("ModFile", "SumFile")
                    JOIN intelligence.dependency_requirements r ON r."TenantId" = {tenant} AND r."BuildId" = {build} AND r."FileOrdinal" = g."ModFile"
                    WHERE g."SumFile" = h."FileOrdinal" AND r."FromPackageOrdinal" IS NULL AND r."Name" = h."Name" AND r."Constraint" = h."Version"
                        AND r."SourceKind" IS DISTINCT FROM {(short)Evidence.DependencySourceKind.Local})
            """).SingleAsync(cancellationToken);
        var hashes = await db.DependencyHashes.Where(x => x.BuildId == build).GroupBy(x => x.Kind)
            .Select(x => new { Kind = x.Key, Rows = x.LongCount() }).OrderBy(x => x.Kind).ToArrayAsync(cancellationToken);

        return new()
        {
            State = issues.Length == 0 ? DependencyCoverageState.Scanned : DependencyCoverageState.Partial, BuildId = build,
            Ecosystems = [.. files.Select(x => (DependencyEcosystem)x.Ecosystem).Distinct().Order()], Issues = issues,
            ReferenceClasses = [.. classes.Select(x => new DependencyReferenceClassCount { Population = (DependencyPopulation)x.Population,
                Ecosystem = (DependencyEcosystem)x.Ecosystem, Class = (DependencyReferenceClass)x.Class, Rows = x.Rows })],
            RecordedHashes = [.. hashes.Select(x => new DependencyHashKindCount { Kind = (DependencyHashKind)x.Kind, Rows = x.Rows })],
            UnlinkedChecksumRows = unlinked
        };
    }
}

public sealed class ListDependencyFilesHandler(CorfedoDbContext db) : IOperationHandler<ListDependencyFilesRequest, ListDependencyFilesResponse>
{
    public async ValueTask<ListDependencyFilesResponse> Handle(ListDependencyFilesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var build = await DependencyReads.AppliedServingBuildAsync(db, request, cancellationToken);
        var after = request.AfterOrdinal ?? -1;
        var rows = await db.DependencyFiles.AsNoTracking().Where(x => x.BuildId == build && x.FileOrdinal > after)
            .OrderBy(x => x.FileOrdinal).Take(request.Limit + 1).ToArrayAsync(cancellationToken);
        var page = rows.Take(request.Limit).ToArray();
        return new()
        {
            BuildId = build, NextOrdinal = rows.Length > request.Limit ? page[^1].FileOrdinal : null,
            Files = [.. page.Select(x => new DependencyFileRow { Ordinal = x.FileOrdinal, Path = x.Path, Ecosystem = (DependencyEcosystem)x.Ecosystem,
                Kind = (DependencyFileKind)x.Kind, Format = x.Format, Bytes = x.Bytes, Outcome = (DependencyFileOutcome)x.Outcome, Code = x.Code })]
        };
    }
}

public sealed class ListDependencyPackagesHandler(CorfedoDbContext db)
    : IOperationHandler<ListDependencyPackagesRequest, ListDependencyPackagesResponse>
{
    public async ValueTask<ListDependencyPackagesResponse> Handle(ListDependencyPackagesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var build = await DependencyReads.AppliedServingBuildAsync(db, request, cancellationToken);
        var after = request.AfterOrdinal ?? -1;
        var rows = await db.DependencyPackages.AsNoTracking().Where(x => x.BuildId == build && x.PackageOrdinal > after)
            .OrderBy(x => x.PackageOrdinal).Take(request.Limit + 1).ToArrayAsync(cancellationToken);
        var page = rows.Take(request.Limit).ToArray();
        if (page.Length == 0) return new() { BuildId = build, Packages = [] };
        int first = page[0].PackageOrdinal, last = page[^1].PackageOrdinal;
        var hashes = await db.DependencyHashes.AsNoTracking()
            .Where(x => x.BuildId == build && x.PackageOrdinal >= first && x.PackageOrdinal <= last).OrderBy(x => x.HashOrdinal).ToArrayAsync(cancellationToken);
        var paths = await DependencyReads.PathsAsync(db, build, page.Select(x => x.FileOrdinal), cancellationToken);
        var owned = hashes.ToLookup(x => x.PackageOrdinal!.Value);
        return new()
        {
            BuildId = build, NextOrdinal = rows.Length > request.Limit ? last : null,
            Packages = [.. page.Select(x => new DependencyPackageRow
            {
                Ordinal = x.PackageOrdinal, Path = paths[x.FileOrdinal], Ecosystem = (DependencyEcosystem)x.Ecosystem, Namespace = x.Namespace,
                Name = x.Name, Version = x.Version, Location = x.Location, Kind = (DependencyKind?)x.Kind, IsDirect = x.IsDirect,
                Provenance = DependencyReads.Provenance(x.SourceKind, x.Source, x.ReferenceKind, x.Reference),
                RecordedHashes = [.. owned[x.PackageOrdinal].Select(h => DependencyReads.Hash(h, paths[h.FileOrdinal]))]
            })]
        };
    }
}

public sealed class ListDependencyRequirementsHandler(CorfedoDbContext db)
    : IOperationHandler<ListDependencyRequirementsRequest, ListDependencyRequirementsResponse>
{
    public async ValueTask<ListDependencyRequirementsResponse> Handle(ListDependencyRequirementsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var build = await DependencyReads.AppliedServingBuildAsync(db, request, cancellationToken);
        var after = request.AfterOrdinal ?? -1;
        var rows = await db.DependencyRequirements.AsNoTracking().Where(x => x.BuildId == build && x.RequirementOrdinal > after)
            .OrderBy(x => x.RequirementOrdinal).Take(request.Limit + 1).ToArrayAsync(cancellationToken);
        var page = rows.Take(request.Limit).ToArray();
        if (page.Length == 0) return new() { BuildId = build, Requirements = [] };
        int first = page[0].RequirementOrdinal, last = page[^1].RequirementOrdinal;
        var hashes = await db.DependencyHashes.AsNoTracking()
            .Where(x => x.BuildId == build && x.RequirementOrdinal >= first && x.RequirementOrdinal <= last).ToArrayAsync(cancellationToken);
        var owned = hashes.ToLookup(x => x.RequirementOrdinal!.Value);

        // A declared, non-local go.mod requirement shows the rows of the go.sum beside it for its module and version.
        var files = await db.DependencyFiles.AsNoTracking().Where(x => x.BuildId == build && (page.Select(r => r.FileOrdinal).Contains(x.FileOrdinal)
            || x.Format == Evidence.DependencyFormats.GoSum)).ToArrayAsync(cancellationToken);
        var sumOf = DependencyReads.GoLinks(files).ToDictionary(x => x.ModFile, x => x.SumFile);
        var linkable = page.Where(x => x.FromPackageOrdinal is null && x.SourceKind != Evidence.DependencySourceKind.Local && sumOf.ContainsKey(x.FileOrdinal)).ToArray();
        var linking = linkable.Select(x => x.RequirementOrdinal).ToHashSet();
        int[] sums = [.. linkable.Select(x => sumOf[x.FileOrdinal]).Distinct()];
        string[] names = [.. linkable.Select(x => x.Name).Distinct()];
        var checksums = linkable.Length == 0 ? [] : await db.DependencyHashes.AsNoTracking()
            .Where(x => x.BuildId == build && sums.Contains(x.FileOrdinal) && x.Name != null && names.Contains(x.Name)).ToArrayAsync(cancellationToken);
        var linked = checksums.ToLookup(x => (x.FileOrdinal, x.Name!, x.Version!));
        var paths = files.ToDictionary(x => x.FileOrdinal, x => x.Path);
        return new()
        {
            BuildId = build, NextOrdinal = rows.Length > request.Limit ? last : null,
            Requirements = [.. page.Select(x => new DependencyRequirementRow
            {
                Ordinal = x.RequirementOrdinal, Path = paths[x.FileOrdinal], FromPackage = x.FromPackageOrdinal, Ecosystem = (DependencyEcosystem)x.Ecosystem,
                Namespace = x.Namespace, Name = x.Name, Constraint = x.Constraint, Kind = (DependencyKind?)x.Kind,
                ResolvedPackage = x.ResolvedPackageOrdinal, Resolution = (DependencyResolution?)x.Resolution,
                Provenance = DependencyReads.Provenance(x.SourceKind, x.Source, x.ReferenceKind, x.Reference), Specification = DependencyReads.Specification(x),
                RecordedHashes = [.. owned[x.RequirementOrdinal]
                    .Concat(linking.Contains(x.RequirementOrdinal) ? linked[(sumOf[x.FileOrdinal], x.Name, x.Constraint)] : [])
                    .OrderBy(h => h.HashOrdinal).Select(h => DependencyReads.Hash(h, paths[h.FileOrdinal]))]
            })]
        };
    }
}
