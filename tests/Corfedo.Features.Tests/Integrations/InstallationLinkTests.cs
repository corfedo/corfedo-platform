using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Integrations;

[Trait("Category", "Integration")]
public sealed class InstallationLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Administrators_page_an_installations_links_newest_first_and_remove_one_with_an_audit()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        var other = await IntegrationTestData.InstallAsync(fixture);
        // Each link is stamped when it is seeded, so the second is newer.
        var older = await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        var newer = await IntegrationTestData.LinkAsync(fixture, installation, fixture.OtherActor, "U0BOB");
        await IntegrationTestData.LinkAsync(fixture, other, fixture.Actor, "U0ADA");
        var admin = Trusted(fixture.Authority);

        var first = await gateway.InvokeAsync(new ListInstallationAccountLinksRequest { InstallationId = installation.InstallationId, Limit = 1 }, admin, Ct);
        var link = Assert.Single(first.Links);
        Assert.Equal((newer.LinkId, "U0BOB", fixture.OtherActor), (link.LinkId, link.ExternalDisplayName, link.ActorId));
        var second = await gateway.InvokeAsync(new ListInstallationAccountLinksRequest
            { InstallationId = installation.InstallationId, Limit = 1, Cursor = first.NextCursor }, admin, Ct);
        Assert.Equal(older.LinkId, Assert.Single(second.Links).LinkId);
        Assert.Null(second.NextCursor);
        // A cursor belongs to its installation's listing.
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ListInstallationAccountLinksRequest
            { InstallationId = other.InstallationId, Cursor = first.NextCursor }, admin, Ct).AsTask())).Code);

        // A member without the Integration administrator role reads and removes nothing; a link is removed only through its installation.
        var member = Trusted(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() });
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new ListInstallationAccountLinksRequest { InstallationId = installation.InstallationId }, member, Ct).AsTask())).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new RemoveInstallationAccountLinkRequest { InstallationId = installation.InstallationId, LinkId = newer.LinkId }, member, Ct).AsTask())).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new RemoveInstallationAccountLinkRequest { InstallationId = other.InstallationId, LinkId = newer.LinkId }, admin, Ct).AsTask())).Code);

        await gateway.InvokeAsync(new RemoveInstallationAccountLinkRequest { InstallationId = installation.InstallationId, LinkId = newer.LinkId }, admin, Ct);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new RemoveInstallationAccountLinkRequest { InstallationId = installation.InstallationId, LinkId = newer.LinkId }, admin, Ct).AsTask())).Code);
        Assert.Equal([older.LinkId], (await gateway.InvokeAsync(new ListInstallationAccountLinksRequest { InstallationId = installation.InstallationId }, admin, Ct))
            .Links.Select(x => x.LinkId));
        Assert.Equal(1, (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = installation.InstallationId }, admin, Ct))
            .Installation.LinkedAccountCount);
        await using var tenant = fixture.TenantDb();
        var audit = await tenant.AuditEvents.SingleAsync(x => x.Action == AuditActions.IntegrationAccountUnlinked.Name, Ct);
        Assert.Equal((installation.InstallationId.ToString("D"), fixture.Actor, "{\"cause\": \"administrator\", \"externalUserId\": \"U0BOB\"}"),
            (audit.SubjectKey, audit.ActorId, audit.Detail));
        await using var system = fixture.SystemDb();
        Assert.Equal([(installation.InstallationId, "U0BOB", IntegrationUnlinkCause.Administrator)],
            (await EventJobs.EventsAsync(system, UnlinkNotices.Definition, Ct)).Select(x => (x.InstallationId, x.ExternalUserId, x.Cause)));
    }

    private static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
