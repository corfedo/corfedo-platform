using Corfedo.Troupe.Testing;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations;
using Corfedo.Features.Integrations.Links;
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
public sealed class IntegrationLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_member_links_an_account_only_from_the_session_that_confirmed_and_only_for_the_requested_external_user()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        var first = await IntegrationTestData.LinkRequestAsync(fixture, installation, "U0ADA");
        var caller = Trusted(fixture.Authority);

        var provider = new LinkProvider(installation.ExternalWorkspaceId);
        using var host = await StartAsync(fixture, provider);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var opened = await gateway.InvokeAsync(new GetIntegrationLinkRequestRequest { RequestId = first.RequestId }, caller, Ct);
        Assert.Equal((IntegrationLinkRequestStatus.Pending, "Acme", "Ada"), (opened.Status, opened.ExternalWorkspaceName, opened.ExternalDisplayName));
        var started = await gateway.InvokeAsync(new ConfirmIntegrationLinkRequestRequest { RequestId = first.RequestId }, caller, Ct);
        Assert.Equal(IntegrationLinkConfirmOutcome.Started, started.Outcome);
        var attempt = provider.Started.Single();
        Assert.StartsWith($"https://slack.test/authorize?state={attempt.State:D}&code_challenge=", started.AuthorizationUrl);

        // Another session of the same actor cannot complete the attempt and does not use it up. Each outcome of a known attempt names its
        // provider; an unknown attempt names none.
        var complete = new CompleteIntegrationLinkAttemptRequest { AttemptId = attempt.State, Code = "U0ADA" };
        var slack = (IntegrationProviderKind?)IntegrationProviderKind.Slack;
        Assert.Equal((IntegrationLinkOutcome.OtherSession, slack), Result(await gateway.InvokeAsync(complete,
            Trusted(fixture.Authority with { ContinuityId = Guid.NewGuid() }), Ct)));
        // The provider confirming another account links nothing and uses the attempt.
        Assert.Equal((IntegrationLinkOutcome.IdentityMismatch, slack), Result(await gateway.InvokeAsync(complete with { Code = "U0EVE" }, caller, Ct)));
        Assert.Equal((IntegrationLinkOutcome.Expired, slack), Result(await gateway.InvokeAsync(complete, caller, Ct)));
        Assert.Equal((IntegrationLinkOutcome.Expired, (IntegrationProviderKind?)null),
            Result(await gateway.InvokeAsync(complete with { AttemptId = Guid.NewGuid() }, caller, Ct)));

        await gateway.InvokeAsync(new ConfirmIntegrationLinkRequestRequest { RequestId = first.RequestId }, caller, Ct);
        var linked = await gateway.InvokeAsync(complete with { AttemptId = provider.Started.Last().State }, caller, Ct);
        Assert.Equal((IntegrationLinkOutcome.Linked, slack), Result(linked));
        // The new link publishes the update of the request's prompt.
        await using (var jobs = fixture.SystemDb())
            Assert.Equal(1, await EventJobs.PublishedAsync(jobs, LinkPromptUpdates.Definition, Ct));
        Assert.Equal(provider.Started.Last().Challenge, Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(provider.Verifiers.Last()))));
        Assert.Equal(IntegrationLinkRequestStatus.Expired,
            (await gateway.InvokeAsync(new GetIntegrationLinkRequestRequest { RequestId = first.RequestId }, caller, Ct)).Status);
        Assert.Equal(1, (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = installation.InstallationId }, caller, Ct))
            .Installation.LinkedAccountCount);

        // The external account is linked to one actor per installation.
        var second = await IntegrationTestData.LinkRequestAsync(fixture, installation, "U0ADA");
        var other = Trusted(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() });
        Assert.Equal(IntegrationLinkConfirmOutcome.AlreadyLinked,
            (await gateway.InvokeAsync(new ConfirmIntegrationLinkRequestRequest { RequestId = second.RequestId }, other, Ct)).Outcome);

        var listed = await gateway.InvokeAsync(new ListIntegrationAccountLinksRequest(), caller, Ct);
        Assert.Equal((linked.Link!.LinkId, "Ada"), (Assert.Single(listed.Links).LinkId, listed.Links[0].ExternalDisplayName));
        Assert.Empty((await gateway.InvokeAsync(new ListIntegrationAccountLinksRequest(), other, Ct)).Links);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new RemoveIntegrationAccountLinkRequest { LinkId = linked.Link.LinkId }, other, Ct).AsTask())).Code);
        await gateway.InvokeAsync(new RemoveIntegrationAccountLinkRequest { LinkId = linked.Link.LinkId }, caller, Ct);
        Assert.Empty((await gateway.InvokeAsync(new ListIntegrationAccountLinksRequest(), caller, Ct)).Links);
        // The removal tells the person in the provider that the link is gone.
        await using (var system = fixture.SystemDb())
            Assert.Equal([(fixture.Tenant, installation.InstallationId, "U0ADA", IntegrationUnlinkCause.Person)],
                (await EventJobs.EventsAsync(system, UnlinkNotices.Definition, Ct)).Select(x => (x.TenantId, x.InstallationId, x.ExternalUserId, x.Cause)));

        await using var db = fixture.TenantDb();
        var audits = await db.AuditEvents.Where(x => x.Action.StartsWith("integration.account.")).OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal(["integration.account.linked", "integration.account.unlinked"], audits.Select(x => x.Action));
        Assert.Equal("{\"cause\": \"requested\", \"externalUserId\": \"U0ADA\"}", audits[1].Detail);
        var members = await db.AuditEventReferences.Where(x => x.Role == AuditReferenceRole.Member && x.Key == fixture.Actor.ToString("D"))
            .Select(x => x.AuditEventId).ToArrayAsync(Ct);
        Assert.All(audits, x => Assert.Contains(x.AuditEventId, members));
    }

    [Fact]
    public async Task Removing_the_member_or_uninstalling_removes_links()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture, null);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.OtherActor, "U0EVE");
        var pending = await IntegrationTestData.LinkRequestAsync(fixture, installation, "U0BOB");

        // The test runs the removal the integrations subscription runs for the event.
        await using (var system = fixture.SystemDb())
            await EventJobs.PauseAsync(host.Services, system, IntegrationsSubscriptions.MembershipRemoved);
        await gateway.InvokeAsync(new RemoveMemberRequest { ActorId = fixture.OtherActor, ExpectedAccessRevision = 1 }, Trusted(fixture.Authority), Ct);
        await using (var system = fixture.SystemDb())
            Assert.Equal(1, await EventJobs.PublishedAsync(system, IntegrationsSubscriptions.MembershipRemoved, Ct));
        var removal = new RemoveMemberLinks { TenantId = fixture.Tenant, ActorId = fixture.OtherActor };
        Assert.Equal(1, await gateway.InvokeSystemAsync(removal, Ct));
        Assert.Equal(0, await gateway.InvokeSystemAsync(removal, Ct));

        await gateway.InvokeAsync(new UninstallIntegrationInstallationRequest { InstallationId = installation.InstallationId, ExpectedRevision = 1 },
            Trusted(fixture.Authority), Ct);
        await using var db = fixture.TenantDb();
        Assert.False(await db.IntegrationAccountLinks.AnyAsync(Ct));
        Assert.False(await db.IntegrationLinkRequests.AnyAsync(x => x.RequestId == pending.RequestId, Ct));
        var unlinked = await db.AuditEvents.SingleAsync(x => x.Action == AuditActions.IntegrationAccountUnlinked.Name, Ct);
        Assert.Equal((AuditSourceKind.Worker, RemoveMemberLinksHandler.Source, "{\"cause\": \"member_removed\", \"externalUserId\": \"U0EVE\"}"),
            (unlinked.Source, unlinked.SourceName, unlinked.Detail));
        Assert.Equal("{\"links\": 1}", (await db.AuditEvents.SingleAsync(x => x.Action == AuditActions.IntegrationUninstalled.Name, Ct)).Detail);
        // The member's removed link tells its person; the links removed with the installation tell no one.
        await using (var system = fixture.SystemDb())
            Assert.Equal([(installation.InstallationId, "U0EVE", IntegrationUnlinkCause.MembershipEnded)],
                (await EventJobs.EventsAsync(system, UnlinkNotices.Definition, Ct)).Select(x => (x.InstallationId, x.ExternalUserId, x.Cause)));
    }

    // A removal handled after the member rejoined removes the link made before it, and a rerun keeps the link made after the rejoin.
    [Fact]
    public async Task A_late_or_repeated_member_removal_keeps_links_made_after_the_member_rejoined()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture, null);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        var before = await IntegrationTestData.LinkAsync(fixture, installation, fixture.OtherActor, "U0EVE");

        await using (var system = fixture.SystemDb())
            await EventJobs.PauseAsync(host.Services, system, IntegrationsSubscriptions.MembershipRemoved);
        await gateway.InvokeAsync(new RemoveMemberRequest { ActorId = fixture.OtherActor, ExpectedAccessRevision = 1 }, Trusted(fixture.Authority), Ct);
        long removal;
        await using (var system = fixture.SystemDb())
        {
            var member = system.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor);
            removal = await member.Select(x => x.CredentialRevision).SingleAsync(Ct);
            Assert.True(removal > before.CredentialRevision);
            // Admission restores the same membership row without advancing its credential revision.
            await member.ExecuteUpdateAsync(x => x.SetProperty(y => y.RemovedAt, (DateTimeOffset?)null), Ct);
        }

        var late = new RemoveMemberLinks { TenantId = fixture.Tenant, ActorId = fixture.OtherActor, CredentialRevision = removal };
        Assert.Equal(1, await gateway.InvokeSystemAsync(late, Ct));
        var after = await IntegrationTestData.LinkAsync(fixture, installation, fixture.OtherActor, "U0EVE");
        Assert.Equal(removal, after.CredentialRevision);
        Assert.Equal(0, await gateway.InvokeSystemAsync(late, Ct));

        await using var db = fixture.TenantDb();
        Assert.Equal(after.LinkId, (await db.IntegrationAccountLinks.SingleAsync(Ct)).LinkId);
    }

    // Confirms the external user named by the code, in the given workspace.
    private sealed class LinkProvider(string workspace) : IAccountLinkProvider
    {
        public List<(Guid State, string Challenge)> Started { get; } = [];
        public List<string> Verifiers { get; } = [];
        public IntegrationProvider Provider => IntegrationProvider.Slack;

        public ValueTask<Uri> AuthorizationUrlAsync(AccountLinkInstallation installation, Guid state, string codeChallenge, CancellationToken cancellationToken)
        {
            Started.Add((state, codeChallenge));
            return ValueTask.FromResult(new Uri($"https://slack.test/authorize?state={state:D}&code_challenge={codeChallenge}"));
        }

        public ValueTask<AccountLinkIdentity?> ConfirmAsync(AccountLinkInstallation installation, string code, string codeVerifier, CancellationToken cancellationToken)
        {
            Verifiers.Add(codeVerifier);
            return ValueTask.FromResult<AccountLinkIdentity?>(new() { ExternalUserId = code, ExternalWorkspaceId = workspace });
        }

        public Task LinkedAsync(Data.Context.CorfedoDbContext db, IntegrationAccountLink link, Guid requestId, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    // A test that signs accounts in replaces Slack's account sign-in, the external, with the provider.
    private static async Task<IHost> StartAsync(IdentityFixture fixture, IAccountLinkProvider? provider)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, overrides: provider is null ? null
            : builder => builder.ReplaceForTest<IAccountLinkProvider>(ProfileHost.Owner, ServiceDescriptor.Singleton(provider),
                owner: typeof(Corfedo.Features.Integrations.Slack.Composition.GatewaySlack)));
        await host.StartAsync(Ct);
        return host;
    }

    private static (IntegrationLinkOutcome, IntegrationProviderKind?) Result(CompleteIntegrationLinkAttemptResponse response) => (response.Outcome, response.Provider);
}
