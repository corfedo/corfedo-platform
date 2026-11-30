using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Work;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Tests.Dependencies;

[Trait("Category", "Integration")]
public sealed class PulumiDependencyAcceptanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Consumer_requirements_survive_projection_and_authorized_reads_without_a_producer()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync();
        var build = await f.AcceptAsync(dependencies: DependencyPayloads.Engine("pulumi"));
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        Assert.Equal(JobResultKind.Completed, (await DependencyProjectionTests.RunAsync(f)).Kind);

        var coverage = await SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId });
        Assert.Equal((DependencyCoverageState.Partial, build.TargetBuildId), (coverage.State, coverage.BuildId!.Value));
        Assert.Equal([DependencyEcosystem.Pulumi], coverage.Ecosystems);
        var issue = Assert.Single(coverage.Issues);
        Assert.Equal(("unsupported/Pulumi.yaml", DependencyFileOutcome.UnsupportedFormat, "package-form"), (issue.Path, issue.Outcome, issue.Code));
        Assert.Equal([(DependencyReferenceClass.Commit, 1L), (DependencyReferenceClass.Movable, 2L), (DependencyReferenceClass.Local, 2L),
            (DependencyReferenceClass.Unclassified, 1L)], coverage.ReferenceClasses.Select(x => (x.Class, x.Rows)));
        Assert.All(coverage.ReferenceClasses, x => Assert.Equal((DependencyPopulation.Declared, DependencyEcosystem.Pulumi), (x.Population, x.Ecosystem)));
        Assert.Empty(coverage.RecordedHashes);
        Assert.Empty((await SendAsync(f, new ListDependencyPackagesRequest { RepositoryId = f.RepositoryId })).Packages);

        var files = (await SendAsync(f, new ListDependencyFilesRequest { RepositoryId = f.RepositoryId })).Files;
        Assert.Equal([("Pulumi.yaml", "pulumi-project"), ("components/PulumiPlugin.json", "pulumi-plugin"),
            ("unsupported/Pulumi.yaml", "pulumi-project")], files.Select(x => (x.Path, x.Format)));
        var requirements = new List<DependencyRequirementRow>();
        ListDependencyRequirementsResponse? page = null;
        do
        {
            page = await SendAsync(f, new ListDependencyRequirementsRequest { RepositoryId = f.RepositoryId, BuildId = page?.BuildId,
                AfterOrdinal = page?.NextOrdinal, Limit = 2 });
            Assert.Equal(build.TargetBuildId, page.BuildId);
            requirements.AddRange(page.Requirements);
        } while (page.NextOrdinal is not null);
        Assert.Equal(Enumerable.Range(0, 6), requirements.Select(x => x.Ordinal));
        Assert.Equal(["networking", "pinned", "local", "unpinned", "shared", "local"], requirements.Select(x => x.Name));
        Assert.Equal(["Pulumi.yaml", "Pulumi.yaml", "Pulumi.yaml", "Pulumi.yaml", "components/PulumiPlugin.json", "components/PulumiPlugin.json"],
            requirements.Select(x => x.Path));
        Assert.Equal(["v1.3.0", "0123456789abcdef0123456789abcdef01234567", "", "", "v2.0.0", ""], requirements.Select(x => x.Constraint));
        Assert.Equal(["https://github.com/acme/pulumi-networking.git/components/shared", "https://git.example/acme/components.git/networking",
            "../../components/shared", "https://github.com/acme/pulumi-database", "https://git.example/acme/shared.git/python", "./nested"],
            requirements.Select(x => x.Provenance.Source));
        Assert.Equal([DependencySourceKind.Git, DependencySourceKind.Git, DependencySourceKind.Local, DependencySourceKind.Git,
            DependencySourceKind.Git, DependencySourceKind.Local], requirements.Select(x => x.Provenance.SourceKind));
        Assert.Equal([DependencyReferenceKind.Symbolic, DependencyReferenceKind.Commit, DependencyReferenceKind.Location, null,
            DependencyReferenceKind.Symbolic, DependencyReferenceKind.Location], requirements.Select(x => x.Provenance.ReferenceKind));
        Assert.Equal(["v1.3.0", "0123456789abcdef0123456789abcdef01234567", null, null, "v2.0.0", null], requirements.Select(x => x.Provenance.Reference));
        Assert.All(requirements, x =>
        {
            Assert.Equal((DependencyEcosystem.Pulumi, DependencyKind.Runtime), (x.Ecosystem, x.Kind!.Value));
            Assert.Null(x.Namespace); Assert.Null(x.FromPackage); Assert.Null(x.ResolvedPackage); Assert.Null(x.Resolution);
            Assert.Empty(x.RecordedHashes);
        });

        await using (var db = f.Forge.Identity.TenantDb())
        {
            Assert.Equal(Evidence.DependencyProjectionOutcome.Applied, (await db.DependencyProjectionVersions.SingleAsync(Ct)).Outcome);
            var stored = await db.DependencyRequirements.OrderBy(x => x.RequirementOrdinal).ToArrayAsync(Ct);
            Assert.Equal(requirements.Select(x => (x.Name, x.Provenance.Source, x.Provenance.Reference)), stored.Select(x => (x.Name, x.Source, x.Reference)));
            Assert.Empty(await db.PublishedDependencyPackages.ToArrayAsync(Ct));
        }

        var repository = await SendAsync(f, new ListRepositoryDependenciesRequest { RepositoryId = f.RepositoryId, Ecosystem = DependencyEcosystem.Pulumi });
        Assert.Equal(["networking", "pinned", "shared", "unpinned"], repository.Rows.Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.All(repository.Rows, x => Assert.Equal((DependencyEcosystem.Pulumi, PackageOrigin.Declared), (x.Ecosystem, x.Origin)));
        var usage = await SendAsync(f, new GetPackageUsageRequest { Ecosystem = DependencyEcosystem.Pulumi, Name = "networking" });
        Assert.False(usage.AdvisoriesSupported);
        var version = Assert.Single(usage.Versions);
        Assert.Equal((PackageOrigin.Declared, "v1.3.0", 1L), (version.Origin, version.Text, version.Repositories));

        var other = f.Forge.Identity.Authority with { TenantId = f.Forge.Identity.OtherTenant };
        var withoutDependencies = f.Forge.Identity.Authority with
        {
            Permissions = new() { Repository = RepositoryPermissions.ActiveAll & ~RepositoryPermissions.DependenciesRead }
        };
        foreach (var authority in new[] { other, withoutDependencies })
        {
            var error = await Assert.ThrowsAsync<OperationFailure>(() => SendAsync(f,
                new ListDependencyRequirementsRequest { RepositoryId = f.RepositoryId }, authority));
            Assert.Equal(FailureCode.PermissionDenied, error.Code);
        }
    }

    private static async Task<T> SendAsync<T>(ServingFixture f, IOperation<T> request, InvocationAuthority? authority = null) =>
        await f.Forge.GatewayDestination.InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority ?? f.Forge.Identity.Authority), Ct);
}
