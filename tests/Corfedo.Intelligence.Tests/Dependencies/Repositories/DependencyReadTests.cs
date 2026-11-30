using Corfedo.Runtime.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Intelligence.Dependencies;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Tests.Dependencies.Repositories;

[Trait("Category", "Integration")]
public sealed class DependencyReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Coverage_follows_the_serving_build_and_a_failed_or_outdated_projection_never_reads_as_scanned()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        Assert.Equal(DependencyCoverageState.NotIndexed, (await CoverageAsync(f)).State);

        var first = await f.AcceptAsync(dependencies: DependencyPayloads.Sample());
        await PublishAsync(f, node, first);
        var pending = await CoverageAsync(f);
        Assert.Equal((DependencyCoverageState.Pending, first.TargetBuildId), (pending.State, pending.BuildId!.Value));
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => SendAsync(f, new ListDependencyFilesRequest { RepositoryId = f.RepositoryId }))).Code);

        Assert.Equal(Corfedo.Work.JobResultKind.Completed, (await DependencyProjectionTests.RunAsync(f)).Kind);
        var partial = await CoverageAsync(f);
        Assert.Equal(DependencyCoverageState.Partial, partial.State);
        Assert.Equal([DependencyEcosystem.Npm, DependencyEcosystem.Go], partial.Ecosystems);
        var issue = Assert.Single(partial.Issues);
        Assert.Equal(("bad/package.json", DependencyFileOutcome.Malformed, "syntax"), (issue.Path, issue.Outcome, issue.Code!));

        await using (var db = f.Forge.Identity.SystemDb())
            await db.Database.ExecuteSqlAsync($"""
                UPDATE indexing.builds SET "CapturedSettings" = jsonb_set("CapturedSettings", {new[] { "DependenciesEnabled" }}, 'false')
                WHERE "BuildId" = {first.TargetBuildId}
                """, Ct);
        Assert.Equal(DependencyCoverageState.Disabled, (await CoverageAsync(f)).State);

        var invalid = DependencyPayloads.Empty(); invalid["exact"] = true;
        var second = await f.AcceptAsync(dependencies: invalid);
        await PublishAsync(f, node, second);
        Assert.Equal(Corfedo.Work.JobResultKind.Completed, (await DependencyProjectionTests.RunAsync(f)).Kind);
        var failed = await CoverageAsync(f);
        Assert.Equal((DependencyCoverageState.Failed, second.TargetBuildId, DependencyProjection.InvalidArtifact), (failed.State, failed.BuildId!.Value, failed.Error!));
        Assert.Empty(failed.ReferenceClasses);
    }

    // Local applies first, then the class order; lockfile-root and package-owned requirements are not declared rows; a go.mod
    // requirement has a recorded hash only through a go-module-h1 row of the go.sum beside it.
    [Fact]
    public async Task Reference_classes_separate_content_addressed_exact_and_movable_rows_and_report_hashes_per_kind()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var build = await ProjectAsync(f, node, Sample());
        var coverage = await CoverageAsync(f);
        Assert.Equal((DependencyCoverageState.Scanned, build), (coverage.State, coverage.BuildId!.Value));
        Assert.Equal([DependencyEcosystem.Npm, DependencyEcosystem.Pypi, DependencyEcosystem.Go, DependencyEcosystem.Docker], coverage.Ecosystems);
        var installed = DependencyPopulation.Installed; var declared = DependencyPopulation.Declared;
        Assert.Equal(
        [
            (installed, DependencyEcosystem.Npm, DependencyReferenceClass.Commit, 1L),
            (installed, DependencyEcosystem.Npm, DependencyReferenceClass.ExactVersionWithRecordedHash, 1L),
            (installed, DependencyEcosystem.Npm, DependencyReferenceClass.ExactVersion, 1L),
            (installed, DependencyEcosystem.Npm, DependencyReferenceClass.LocationWithRecordedHash, 1L),
            (installed, DependencyEcosystem.Npm, DependencyReferenceClass.Location, 1L),
            (installed, DependencyEcosystem.Npm, DependencyReferenceClass.Local, 1L),
            (installed, DependencyEcosystem.Npm, DependencyReferenceClass.Unclassified, 1L),
            (declared, DependencyEcosystem.Npm, DependencyReferenceClass.Movable, 2L),
            (declared, DependencyEcosystem.Npm, DependencyReferenceClass.Local, 1L),
            (declared, DependencyEcosystem.Pypi, DependencyReferenceClass.ExactVersionWithRecordedHash, 1L),
            (declared, DependencyEcosystem.Pypi, DependencyReferenceClass.Unclassified, 1L),
            (declared, DependencyEcosystem.Go, DependencyReferenceClass.ExactVersionWithRecordedHash, 1L),
            (declared, DependencyEcosystem.Go, DependencyReferenceClass.ExactVersion, 2L),
            (declared, DependencyEcosystem.Go, DependencyReferenceClass.Local, 1L),
            (declared, DependencyEcosystem.Docker, DependencyReferenceClass.Digest, 1L)
        ], coverage.ReferenceClasses.Select(x => (x.Population, x.Ecosystem, x.Class, x.Rows)));
        Assert.Equal([(DependencyHashKind.NpmIntegrity, 3L), (DependencyHashKind.PythonDistribution, 1L), (DependencyHashKind.GoModuleH1, 3L),
            (DependencyHashKind.GoModH1, 2L)], coverage.RecordedHashes.Select(x => (x.Kind, x.Rows)));
        // The unrequired module and the locally replaced one.
        Assert.Equal(2, coverage.UnlinkedChecksumRows);
        var json = JsonSerializer.Serialize(coverage, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });
        Assert.DoesNotContain("verified", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Evidence_pages_show_provenance_hashes_and_go_sum_links_and_reject_a_cursor_of_another_build()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var build = await ProjectAsync(f, node, Sample());

        var files = await SendAsync(f, new ListDependencyFilesRequest { RepositoryId = f.RepositoryId, Limit = 4 });
        Assert.Equal((build, 3), (files.BuildId, files.NextOrdinal!.Value));
        Assert.Equal(["package-lock.json", "package.json", "go.mod", "go.sum"], files.Files.Select(x => x.Path));
        Assert.Equal((DependencyFileKind.Checksums, "go-sum"), (files.Files[3].Kind, files.Files[3].Format));
        var rest = await SendAsync(f, new ListDependencyFilesRequest { RepositoryId = f.RepositoryId, BuildId = build, AfterOrdinal = 3 });
        Assert.Equal((3, (int?)null), (rest.Files.Count, rest.NextOrdinal));

        var packages = (await SendAsync(f, new ListDependencyPackagesRequest { RepositoryId = f.RepositoryId, Limit = 2 })).Packages;
        Assert.Equal((DependencySourceKind.Git, DependencyReferenceKind.Commit, Commit), (packages[0].Provenance.SourceKind!.Value,
            packages[0].Provenance.ReferenceKind!.Value, packages[0].Provenance.Reference));
        Assert.Empty(packages[0].RecordedHashes);
        Assert.Equal([("package-lock.json", DependencyHashKind.NpmIntegrity, DependencyHashAlgorithm.Sha512), ("package-lock.json", DependencyHashKind.NpmIntegrity, DependencyHashAlgorithm.Sha1)],
            packages[1].RecordedHashes.Select(x => (x.Path, x.Kind, x.Algorithm!.Value)));

        var requirements = new List<DependencyRequirementRow>();
        ListDependencyRequirementsResponse? page = null;
        do
        {
            page = await SendAsync(f, new ListDependencyRequirementsRequest { RepositoryId = f.RepositoryId, BuildId = page?.BuildId, AfterOrdinal = page?.NextOrdinal, Limit = 5 });
            requirements.AddRange(page.Requirements);
        } while (page.NextOrdinal is not null);
        Assert.Equal(Enumerable.Range(0, 12), requirements.Select(x => x.Ordinal));
        Assert.Equal(((int?)null, (int?)0, (DependencyResolution?)null), (requirements[1].ResolvedPackage, requirements[1].FromPackage, requirements[1].Resolution));
        Assert.Equal([("go.sum", DependencyHashKind.GoModuleH1), ("go.sum", DependencyHashKind.GoModH1)], requirements[5].RecordedHashes.Select(x => (x.Path, x.Kind)));
        Assert.Equal([DependencyHashKind.GoModH1], requirements[6].RecordedHashes.Select(x => x.Kind));
        Assert.Empty(requirements[7].RecordedHashes); Assert.Empty(requirements[8].RecordedHashes);
        Assert.Equal([("requirements.txt", DependencyHashKind.PythonDistribution)], requirements[10].RecordedHashes.Select(x => (x.Path, x.Kind)));
        Assert.Equal((DependencySourceKind.Oci, DependencyReferenceKind.Digest, "sha256:" + new string('b', 64)), (requirements[9].Provenance.SourceKind!.Value,
            requirements[9].Provenance.ReferenceKind!.Value, requirements[9].Provenance.Reference));
        Assert.Equal((DependencyStrength.Strict, "2.31.0"), (requirements[10].Specification.Strength!.Value, requirements[10].Specification.Version));
        Assert.Equal((DependencyGapKind.Empty, (DependencyStrength?)null), (requirements[11].Specification.Gap!.Kind, requirements[11].Specification.Strength));
        Assert.All(requirements, x => Assert.Null(x.Specification.Supplied));

        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => SendAsync(f, new ListDependencyPackagesRequest
            { RepositoryId = f.RepositoryId, BuildId = Guid.NewGuid(), AfterOrdinal = 0 }))).Code);
    }

    [Fact]
    public async Task Another_tenant_and_a_caller_without_dependencies_read_are_denied()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await ProjectAsync(f, node, Sample());
        var other = f.Forge.Identity.Authority with { TenantId = f.Forge.Identity.OtherTenant };
        var withoutDependencies = f.Forge.Identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.ActiveAll & ~RepositoryPermissions.DependenciesRead } };
        foreach (var authority in new[] { other, withoutDependencies })
        {
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId }, authority))).Code);
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => SendAsync(f, new ListDependencyRequirementsRequest { RepositoryId = f.RepositoryId }, authority))).Code);
        }
        Assert.Equal(12, (await SendAsync(f, new ListDependencyRequirementsRequest { RepositoryId = f.RepositoryId })).Requirements.Count);
    }

    private static readonly string Commit = new('a', 40);

    // npm lockfile packages in every installed class; package.json, two go.mod files (one beside go.sum), a Dockerfile and
    // requirements.txt as declared rows; lockfile-root and package-owned requirements that are not declared rows.
    private static DependencyProjectionOutput Sample() => new()
    {
        Files =
        [
            File(0, "package-lock.json", Evidence.DependencyEcosystem.Npm, Evidence.DependencyFileKind.Lockfile, "npm-lock-v3"),
            File(1, "package.json", Evidence.DependencyEcosystem.Npm, Evidence.DependencyFileKind.Manifest, "package-json"),
            File(2, "go.mod", Evidence.DependencyEcosystem.Go, Evidence.DependencyFileKind.Manifest, "go-mod"),
            File(3, "go.sum", Evidence.DependencyEcosystem.Go, Evidence.DependencyFileKind.Checksums, "go-sum"),
            File(4, "tools/go.mod", Evidence.DependencyEcosystem.Go, Evidence.DependencyFileKind.Manifest, "go-mod"),
            File(5, "Dockerfile", Evidence.DependencyEcosystem.Docker, Evidence.DependencyFileKind.Manifest, "dockerfile"),
            File(6, "requirements.txt", Evidence.DependencyEcosystem.Pypi, Evidence.DependencyFileKind.Manifest, "requirements-txt")
        ],
        Packages =
        [
            Package(0, "git-dep", Evidence.DependencySourceKind.Git, Evidence.DependencyReferenceKind.Commit, Commit),
            Package(1, "hashed", null, Evidence.DependencyReferenceKind.Version),
            Package(2, "plain", null, Evidence.DependencyReferenceKind.Version),
            Package(3, "tarball-hashed", Evidence.DependencySourceKind.Url, Evidence.DependencyReferenceKind.Location),
            Package(4, "tarball", Evidence.DependencySourceKind.Url, Evidence.DependencyReferenceKind.Location),
            Package(5, "workspace", Evidence.DependencySourceKind.Local, Evidence.DependencyReferenceKind.Location),
            Package(6, "unknown", null, null)
        ],
        Requirements =
        [
            Requirement(0, 0, null, Evidence.DependencyEcosystem.Npm, "hashed", "^1.0.0", Evidence.DependencySourceKind.Registry, Evidence.DependencyReferenceKind.Range),
            Requirement(1, 0, 0, Evidence.DependencyEcosystem.Npm, "plain", "^2.0.0", Evidence.DependencySourceKind.Registry, Evidence.DependencyReferenceKind.Range),
            Requirement(2, 1, null, Evidence.DependencyEcosystem.Npm, "hashed", "^1.0.0", Evidence.DependencySourceKind.Registry, Evidence.DependencyReferenceKind.Range),
            Requirement(3, 1, null, Evidence.DependencyEcosystem.Npm, "git-dep", "github:x/git-dep#main", Evidence.DependencySourceKind.Git,
                Evidence.DependencyReferenceKind.Symbolic, "main"),
            Requirement(4, 1, null, Evidence.DependencyEcosystem.Npm, "workspace", "file:../workspace", Evidence.DependencySourceKind.Local, Evidence.DependencyReferenceKind.Location),
            Requirement(5, 2, null, Evidence.DependencyEcosystem.Go, "github.com/x/lib", "v1.2.0", null, Evidence.DependencyReferenceKind.Version),
            Requirement(6, 2, null, Evidence.DependencyEcosystem.Go, "github.com/x/mod-only", "v0.1.0", null, Evidence.DependencyReferenceKind.Version),
            Requirement(7, 2, null, Evidence.DependencyEcosystem.Go, "github.com/x/replaced", "v1.0.0", Evidence.DependencySourceKind.Local, Evidence.DependencyReferenceKind.Location),
            Requirement(8, 4, null, Evidence.DependencyEcosystem.Go, "github.com/x/lib", "v1.2.0", null, Evidence.DependencyReferenceKind.Version),
            Requirement(9, 5, null, Evidence.DependencyEcosystem.Docker, "node", "20", Evidence.DependencySourceKind.Oci, Evidence.DependencyReferenceKind.Digest,
                "sha256:" + new string('b', 64)),
            Requirement(10, 6, null, Evidence.DependencyEcosystem.Pypi, "requests", "==2.31.0", Evidence.DependencySourceKind.Registry, Evidence.DependencyReferenceKind.Version),
            Requirement(11, 6, null, Evidence.DependencyEcosystem.Pypi, "flask", "", null, null)
        ],
        Hashes =
        [
            Hash(0, 0, Evidence.DependencyHashKind.NpmIntegrity, Evidence.DependencyHashAlgorithm.Sha512, package: 1),
            Hash(1, 0, Evidence.DependencyHashKind.NpmIntegrity, Evidence.DependencyHashAlgorithm.Sha1, package: 1),
            Hash(2, 0, Evidence.DependencyHashKind.NpmIntegrity, Evidence.DependencyHashAlgorithm.Sha512, package: 3),
            Hash(3, 3, Evidence.DependencyHashKind.GoModuleH1, Evidence.DependencyHashAlgorithm.Sha256, module: ("github.com/x/lib", "v1.2.0")),
            Hash(4, 3, Evidence.DependencyHashKind.GoModH1, Evidence.DependencyHashAlgorithm.Sha256, module: ("github.com/x/lib", "v1.2.0")),
            Hash(5, 3, Evidence.DependencyHashKind.GoModH1, Evidence.DependencyHashAlgorithm.Sha256, module: ("github.com/x/mod-only", "v0.1.0")),
            Hash(6, 3, Evidence.DependencyHashKind.GoModuleH1, Evidence.DependencyHashAlgorithm.Sha256, module: ("github.com/x/unrequired", "v3.0.0")),
            Hash(7, 3, Evidence.DependencyHashKind.GoModuleH1, Evidence.DependencyHashAlgorithm.Sha256, module: ("github.com/x/replaced", "v1.0.0")),
            Hash(8, 6, Evidence.DependencyHashKind.PythonDistribution, Evidence.DependencyHashAlgorithm.Sha256, requirement: 10)
        ]
    };

    private static Evidence.DependencyFile File(int ordinal, string path, Evidence.DependencyEcosystem ecosystem, Evidence.DependencyFileKind kind, string format) => new()
    {
        FileOrdinal = ordinal, Path = path, Ecosystem = ecosystem, Kind = kind, Format = format, Bytes = 100, Outcome = Evidence.DependencyFileOutcome.Parsed
    };

    private static Evidence.DependencyPackage Package(int ordinal, string name, Evidence.DependencySourceKind? sourceKind,
        Evidence.DependencyReferenceKind? referenceKind, string? reference = null) => new()
    {
        PackageOrdinal = ordinal, FileOrdinal = 0, Ecosystem = Evidence.DependencyEcosystem.Npm, Name = name, Version = "1.0.0",
        SourceKind = sourceKind, ReferenceKind = referenceKind, Reference = reference
    };

    private static Evidence.DependencyRequirement Requirement(int ordinal, int file, int? from, Evidence.DependencyEcosystem ecosystem, string name, string constraint,
        Evidence.DependencySourceKind? sourceKind, Evidence.DependencyReferenceKind? referenceKind, string? reference = null) => new()
    {
        RequirementOrdinal = ordinal, FileOrdinal = file, FromPackageOrdinal = from, Ecosystem = ecosystem, Name = name, Constraint = constraint,
        SourceKind = sourceKind, ReferenceKind = referenceKind, Reference = reference,
        Strength = referenceKind is Evidence.DependencyReferenceKind.Version or Evidence.DependencyReferenceKind.Range ? Evidence.DependencyStrength.Strict : null,
        Version = referenceKind == Evidence.DependencyReferenceKind.Version ? constraint.TrimStart('=') : null,
        GapKind = referenceKind is null ? Evidence.DependencyGapKind.Empty : null
    };

    private static Evidence.DependencyHash Hash(int ordinal, int file, Evidence.DependencyHashKind kind, Evidence.DependencyHashAlgorithm algorithm,
        int? package = null, int? requirement = null, (string Name, string Version)? module = null) => new()
    {
        HashOrdinal = ordinal, FileOrdinal = file, PackageOrdinal = package, RequirementOrdinal = requirement, Name = module?.Name, Version = module?.Version,
        Kind = kind, Algorithm = algorithm, Value = $"h{ordinal}"
    };

    // Accepts and publishes a build, then applies the given evidence as its projection.
    private static async Task<Guid> ProjectAsync(ServingFixture f, Corfedo.Engine.Protocol.V1.RegisterNodeRequest node, DependencyProjectionOutput output)
    {
        var build = await f.AcceptAsync();
        await PublishAsync(f, node, build);
        await using var db = DependencyProjectionTests.Db(f);
        await using var job = await DependencyProjectionTests.RunningJobAsync(f);
        Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, build.TargetBuildId, output, Ct));
        return build.TargetBuildId;
    }

    private static async Task PublishAsync(ServingFixture f, Corfedo.Engine.Protocol.V1.RegisterNodeRequest node, Corfedo.Testing.Hosting.Fleet.FleetRepository build)
    {
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
    }

    private static Task<GetDependencyCoverageResponse> CoverageAsync(ServingFixture f) => SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId });

    private static async Task<T> SendAsync<T>(ServingFixture f, IOperation<T> request, InvocationAuthority? authority = null) =>
        await f.Forge.GatewayDestination.InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority ?? f.Forge.Identity.Authority), Ct);
}
