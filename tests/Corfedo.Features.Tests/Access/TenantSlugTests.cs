using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Tests.Access.Setup;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class TenantSlugTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_administrator_changes_the_slug_and_keeps_every_previous_slug_as_an_alias()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        Assert.Equal("renamed", (await Change(host, fixture, "renamed")).Slug);
        Assert.Equal("tenant-a", (await Change(host, fixture, "tenant-a")).Slug);
        Assert.Equal("tenant-a", (await Change(host, fixture, "tenant-a")).Slug);

        await using var db = fixture.TenantDb();
        Assert.Equal("tenant-a", (await db.Tenants.SingleAsync(Ct)).Slug);
        Assert.Equal(["renamed", "tenant-a"], await db.TenantSlugs.OrderBy(x => x.Slug).Select(x => x.Slug).ToArrayAsync(Ct));
        var audits = await db.AuditEvents.OrderBy(x => x.CreatedAt).ToArrayAsync(Ct);
        Assert.Equal([new AuditChange<string> { From = "tenant-a", To = "renamed" }, new AuditChange<string> { From = "renamed", To = "tenant-a" }],
            audits.Select(x => JsonSerializer.Deserialize<AuditChange<string>>(x.Detail!, JsonSerializerOptions.Web)));
        Assert.All(audits, x =>
        {
            Assert.Equal("tenant.slug.changed", x.Action);
            Assert.Equal(fixture.Actor, x.ActorId);
            Assert.Equal(fixture.Tenant.ToString("D"), x.SubjectKey);
        });
        // Slugs are not part of any cached authority; each change only moves the workspace's canonical host.
        Assert.All(await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).ToArrayAsync(Ct),
            x => Assert.Equal((Corfedo.Data.Entities.System.ChangeKind.TenantHost, fixture.Tenant), (x.Kind, x.TenantId)));
    }

    [Fact]
    public async Task A_slug_another_tenant_has_used_cannot_be_taken()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var other = fixture.TenantDb(fixture.OtherTenant))
        {
            (await other.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, Ct)).Role = MembershipRole.Administrator;
            await other.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        Assert.Equal("other-current", (await Change(host, fixture.Authority with { TenantId = fixture.OtherTenant }, "other-current")).Slug);
        // The other tenant's current slug, and its previous slug, which only its alias holds.
        foreach (var taken in new[] { "other-current", "tenant-b" })
            Assert.Equal(FailureCode.AlreadyExists, (await Assert.ThrowsAsync<OperationFailure>(() => Change(host, fixture, taken))).Code);

        await using var db = fixture.TenantDb();
        Assert.Equal("tenant-a", (await db.Tenants.SingleAsync(Ct)).Slug);
        Assert.Equal(["tenant-a"], await db.TenantSlugs.Select(x => x.Slug).ToArrayAsync(Ct));
        Assert.Empty(await db.AuditEvents.ToArrayAsync(Ct));
        await using var check = fixture.TenantDb(fixture.OtherTenant);
        Assert.Equal(["other-current", "tenant-b"], await check.TenantSlugs.OrderBy(x => x.Slug).Select(x => x.Slug).ToArrayAsync(Ct));
    }

    [Fact]
    public async Task Setup_records_the_new_workspace_slug_and_cannot_take_a_slug_another_tenant_has_used()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        Assert.Equal("renamed", (await Change(host, fixture, "renamed")).Slug);
        await SetupTests.UnsetAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var session = await SetupTests.SetupSessionAsync(fixture);
        // Another tenant's current slug, and a previous slug only its alias holds.
        foreach (var taken in new[] { "tenant-b", "tenant-a" })
            await SetupTests.AssertFailsAsync(FailureCode.AlreadyExists,
                () => gateway.InvokeAsync(new CreateSetupWorkspaceRequest { Name = "Acme", Slug = taken }, session, Ct));

        var workspace = (await gateway.InvokeAsync(new CreateSetupWorkspaceRequest { Name = "Acme", Slug = "acme" }, session, Ct)).Workspace;
        await using var db = fixture.TenantDb(workspace.TenantId);
        Assert.Equal(["acme"], await db.TenantSlugs.Select(x => x.Slug).ToArrayAsync(Ct));
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("assets")]
    [InlineData("Upper")]
    [InlineData("a")]
    [InlineData("double--hyphen")]
    public async Task Reserved_and_malformed_slugs_are_invalid_arguments(string slug)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Change(host, fixture, slug))).Code);
    }

    [Fact]
    public async Task Changing_the_slug_requires_settings_write()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await host.Services.GetRequiredService<OperationInvoker>()
            .InvokeAsync(new ChangeTenantSlugRequest { Slug = "renamed" }, new TrustedInvocation(AccessTransport.TestSender(), member), Ct));
        Assert.Equal(FailureCode.PermissionDenied, failure.Code);
        await using var db = fixture.TenantDb();
        Assert.Equal("tenant-a", (await db.Tenants.SingleAsync(Ct)).Slug);
    }

    private static Task<ChangeTenantSlugResponse> Change(IHost host, IdentityFixture fixture, string slug) => Change(host, fixture.Authority, slug);

    private static async Task<ChangeTenantSlugResponse> Change(IHost host, InvocationAuthority authority, string slug) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(new ChangeTenantSlugRequest { Slug = slug },
            new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
