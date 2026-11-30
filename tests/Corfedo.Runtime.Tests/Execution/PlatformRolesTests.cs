using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Tests.Execution;

[Trait("Category", "Unit")]
public sealed class PlatformRolesTests
{
    private static readonly OperationCatalogue Catalogue = Corfedo.Generated.Operations.Create();

    [Fact]
    public void Roles_have_stable_names_and_only_gateway_ai_api_and_ai_scripts_are_exposed_owners()
    {
        foreach (var role in Enum.GetValues<PlatformRole>()) Assert.Equal(role, PlatformRoles.Parse(PlatformRoles.Name(role)));
        Assert.Equal(("ai-api", "ai-executor", "ai-scripts", "webhooks"), (PlatformRoles.Name(PlatformRole.AiApi), PlatformRoles.Name(PlatformRole.AiExecutor),
            PlatformRoles.Name(PlatformRole.AiScripts), PlatformRoles.Name(PlatformRole.Webhooks)));
        Assert.Null(PlatformRoles.Parse("unknown"));
        PlatformRole[] owners = [PlatformRole.Gateway, PlatformRole.AiApi, PlatformRole.AiScripts];
        Assert.Equal(owners, Enum.GetValues<PlatformRole>().Where(role =>
            typeof(PlatformRole).GetField(role.ToString())!.IsDefined(typeof(ExposedOwnerAttribute), false)));
        Assert.All(Catalogue.Operations.Where(x => x.Exposure != RoleSet.None), x => Assert.Contains(x.Owner, owners));
    }

    [Theory]
    [InlineData("https://gateway:8443/", true)]
    [InlineData("https://gateway/", true)]
    [InlineData("dns:///gateway:8443", true)]
    [InlineData("dns:///gateway.corfedo.svc.cluster.local:8443", true)]
    [InlineData("http://gateway:8443/", true)]
    [InlineData("http://gateway:8443/path", false)]
    [InlineData("ftp://gateway:8443/", false)]
    [InlineData("https://gateway:8443/path", false)]
    [InlineData("https://user@gateway:8443/", false)]
    [InlineData("dns:///gateway", false)]
    [InlineData("dns:///gateway:0", false)]
    [InlineData("dns://resolver/gateway:8443", false)]
    [InlineData("dns:///gateway:8443/path", false)]
    public void Remote_addresses_are_direct_https_or_http_or_balanced_dns(string address, bool valid) =>
        Assert.Equal(valid, PlatformRoles.IsRemoteAddress(new Uri(address)));

    [Fact]
    public async Task Operations_of_owners_this_process_does_not_host_are_rejected()
    {
        using var host = InvokerServices.Build(new HostedOwners([PlatformRole.Control]));
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var authority = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(),
            Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30),
            ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
            Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser } };
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await invoker.InvokeAsync(new ProbeRequest(), new(InvokerServices.Sender, authority),
            TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.Unavailable, error.Code);
    }

    [Fact]
    public void Integrations_reach_only_run_start_cancellation_watch_and_the_conversation_read_and_only_integrations_assert_their_channel()
    {
        Assert.Equal(["ai.conversations.get", "ai.runs.cancel", "ai.runs.start", "ai.runs.watch"], Catalogue.Operations.Where(x => x.Exposure.Contains(PlatformRole.Integrations))
            .Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.Equal([PlatformRole.Integrations], Enum.GetValues<PlatformRole>().Where(role => Workloads.Caller(role)?.Channels.Contains(InvocationChannel.Integration) == true));
        Assert.Equal(new InvocationCaller(PlatformRole.Integrations, AssertionKind.Direct, ChannelSet.Integration), Workloads.Caller(PlatformRole.Integrations));
        Assert.Equal(ChannelSet.Api, Workloads.Caller(PlatformRole.Api)!.Channels);
    }

    [Fact]
    public void Webhooks_and_scim_send_nothing_and_have_no_remote_caller_policy()
    {
        foreach (var role in new[] { PlatformRole.Webhooks, PlatformRole.Scim })
        {
            Assert.Null(Workloads.Caller(role));
            Assert.Throws<ArgumentException>(() => Workloads.Remote(role));
        }
        Assert.Equal(Workloads.Caller(PlatformRole.Api)! with { Remote = true }, Workloads.Remote(PlatformRole.Api));
    }

    [Fact]
    public void The_issuer_alone_reaches_only_sign_in_completion_and_only_the_issuer_asserts_its_channel_for_either_flow()
    {
        Assert.Equal(["access.membership.admit", "access.provisioning.proof.record", "access.setup.test.record", "access.sign_in.test.record"],
            Catalogue.Operations.Where(x => x.Exposure.Contains(PlatformRole.Issuer)).Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.All(Catalogue.Operations.Where(x => x.Exposure.Contains(PlatformRole.Issuer)), x => Assert.Equal(RoleSet.Issuer, x.Exposure));
        Assert.Equal([PlatformRole.Issuer], Enum.GetValues<PlatformRole>().Where(role => Workloads.Caller(role)?.Channels.Contains(InvocationChannel.Issuer) == true));
        Assert.Equal(new InvocationCaller(PlatformRole.Issuer, AssertionKind.Direct, ChannelSet.Issuer) { Origins = ChannelSet.Browser | ChannelSet.Issuer },
            Workloads.Caller(PlatformRole.Issuer));
    }

    // Agent tool calls reach Gateway operations only: an AI API operation would let a run start or steer runs.
    [Fact]
    public void No_ai_api_operation_is_exposed_to_a_run_bound_workload()
    {
        var runBound = Enum.GetValues<PlatformRole>().Where(role => Workloads.Caller(role)?.Assertion == AssertionKind.RunBound).ToArray();
        Assert.NotEmpty(runBound);
        Assert.Empty(Catalogue.Operations.Where(x => x.Owner == PlatformRole.AiApi && runBound.Any(role => x.Exposure.Contains(role))).Select(x => x.Id));
    }

    // Scripts call the Gateway operations of the catalog tools, as the AI executor does; only the executor starts a script.
    [Fact]
    public void The_script_role_reaches_exactly_the_tool_operations_and_only_the_executor_runs_scripts()
    {
        Assert.Equal(["catalog.repositories.resolve", "catalog.repository_choices.list", "dependencies.packages.complete", "dependencies.packages.directory", "dependencies.packages.repositories",
            "dependencies.packages.usage", "dependencies.repository.list", "search.code", "search.files.read", "search.tree.list", "search.usages.find",
            "security.advisories.get", "security.advisories.list", "security.findings.get", "security.findings.list", "security.repository_findings.list"],
            Catalogue.Operations.Where(x => x.Exposure.Contains(PlatformRole.AiScripts)).Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.All(Catalogue.Operations.Where(x => x.Exposure.Contains(PlatformRole.AiScripts)), x => Assert.Equal(PlatformRole.Gateway, x.Owner));
        Assert.Equal(Catalogue.Operations.Where(x => x.Exposure.Contains(PlatformRole.AiScripts)).Select(x => x.Id).Append("ai.scripts.run").Order(StringComparer.Ordinal),
            Catalogue.Operations.Where(x => x.Exposure.Contains(PlatformRole.AiExecutor)).Select(x => x.Id).Order(StringComparer.Ordinal));
        var run = Assert.Single(Catalogue.Operations, x => x.Id == "ai.scripts.run");
        Assert.Equal((PlatformRole.AiScripts, RoleSet.AiExecutor), (run.Owner, run.Exposure));
        Assert.Equal(new InvocationCaller(PlatformRole.AiScripts, AssertionKind.RunBound, ChannelSet.Ai), Workloads.Caller(PlatformRole.AiScripts));
    }

    [Fact]
    public void Role_numeric_values_are_stable()
    {
        Assert.Equal((8, 9, 10, 11, 12, 13), ((int)PlatformRole.Issuer, (int)PlatformRole.Webhooks, (int)PlatformRole.Integrations, (int)PlatformRole.AiScripts,
            (int)PlatformRole.Operator, (int)PlatformRole.Scim));
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 }, Enum.GetValues<PlatformRole>().Select(x => (int)x).Order());
    }
}
