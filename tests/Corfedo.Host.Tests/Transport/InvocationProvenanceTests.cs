using Corfedo.Data.Execution;
using Corfedo.Troupe.Testing;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Search.History;
using MessagePack;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Search;

namespace Corfedo.Host.Tests.Transport;

[Trait("Category", "Integration")]
public sealed class InvocationProvenanceTests
{
    // Actual local and authenticated gRPC access handlers receive identical bounded provenance in their fresh destination scope; PostgreSQL authorization still succeeds.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Provenance_survives_local_and_authenticated_grpc_dispatch(bool remote)
    {
        await using var f = await IdentityFixture.CreateAsync(); var observed = new ConcurrentQueue<InvocationAuthority>();
        var connection = await f.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register, connectionOverride: connection,
            // The authority each product context is created under: the context is activated as its composed type registration activates it,
            // after recording the scope's authority.
            overrides: builder => builder.ReplaceForTest<CorfedoDbContext>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider =>
            {
                // System operations, such as the Gateway's startup reconciliation, run without an actor.
                if (provider.GetRequiredService<DatabaseAccessScope>().Kind == DatabaseAccessKind.Tenant)
                    observed.Enqueue(provider.GetRequiredService<InvocationContext>().Authority);
                return ActivatorUtilities.CreateInstance<CorfedoDbContext>(provider);
            })));
        var caller = f.Authority with { Provenance = f.Authority.Provenance with { UserAgent = new string('a', 512), ClientName = new string('n', 128), ClientVersion = new string('v', 64), NetworkAddress = "2001:db8::1" } };
        Assert.Equal(f.Actor, ((await (remote ? transport.Remote : transport.Local).InvokeAsync(new GetTenantAccessRequest(), caller, TestContext.Current.CancellationToken)).Access).ActorId);
        Assert.NotEmpty(observed); Assert.All(observed, actual => Assert.Equal(caller, actual));
        Assert.Equal(InvocationPerformerKind.Actor, caller.Provenance.PerformerKind);
        Assert.DoesNotContain(caller.Provenance.UserAgent, caller.ToString()); Assert.DoesNotContain(caller.Provenance.NetworkAddress, caller.ToString());
    }

    // The authenticated browser workload cannot assert an API, MCP or AI channel, even when the delegated record is internally well-formed.
    [Theory]
    [InlineData(InvocationChannel.Api)] [InlineData(InvocationChannel.Mcp)] [InlineData(InvocationChannel.Ai)]
    public async Task Authenticated_workload_cannot_choose_another_channel(InvocationChannel channel)
    {
        await using var f = await IdentityFixture.CreateAsync(); var capture = new DatabaseCommandCapture();
        var connection = await f.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register, connectionOverride: connection, channel: InvocationChannel.Browser,
            interceptor: capture);
        var caller = ForChannel(f.Authority, channel);
        caller.Validate(); capture.Reset();
        var error = await Assert.ThrowsAsync<OperationFailure>(() => transport.Remote.InvokeAsync(new GetTenantAccessRequest(), caller, TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(FailureCode.PermissionDenied, error.Code);
        Assert.Equal("This workload cannot assert this actor invocation.", error.Message);
        Assert.Empty(capture.Commands);
    }

    // The issuer's certificate reaches sign-in completion and nothing else, and asserts only the Issuer channel for it.
    [Fact]
    public async Task The_issuer_workload_invokes_only_workspace_admission()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register, channel: InvocationChannel.Issuer);
        var issuer = ForChannel(f.Authority, InvocationChannel.Issuer);
        Assert.Equal(AccessAdmission.Member,
            (await transport.Remote.InvokeAsync(new AdmitMembershipRequest(), issuer, TestContext.Current.CancellationToken)).Admission);
        var other = await Assert.ThrowsAsync<OperationFailure>(() =>
            transport.Remote.InvokeAsync(new GetTenantAccessRequest(), issuer, TestContext.Current.CancellationToken).AsTask());
        Assert.Equal((FailureCode.PermissionDenied, "This workload cannot invoke this operation."), (other.Code, other.Message));
        foreach (var spoofed in new[] { InvocationChannel.Browser, InvocationChannel.Api, InvocationChannel.Mcp })
        {
            var error = await Assert.ThrowsAsync<OperationFailure>(() => transport.Remote.InvokeAsync(new AdmitMembershipRequest(),
                ForChannel(f.Authority, spoofed), TestContext.Current.CancellationToken).AsTask());
            Assert.Equal((FailureCode.PermissionDenied, "This workload cannot assert this actor invocation."), (error.Code, error.Message));
        }
    }

    // An operation exposed to other workloads fails alike in process and over the workload's certificate, whatever channel the authority
    // states, before any database work.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task A_workload_outside_an_operations_exposure_cannot_invoke_it(bool remote)
    {
        await using var f = await IdentityFixture.CreateAsync(); var capture = new DatabaseCommandCapture();
        var connection = await f.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register, connectionOverride: connection, channel: InvocationChannel.Browser,
            interceptor: capture);
        capture.Reset();
        foreach (var channel in new[] { InvocationChannel.Browser, InvocationChannel.Issuer })
        {
            var error = await Assert.ThrowsAsync<OperationFailure>(() => (remote ? transport.Remote : transport.Local).InvokeAsync(new AdmitMembershipRequest(),
                ForChannel(f.Authority, channel), TestContext.Current.CancellationToken).AsTask());
            Assert.Equal((FailureCode.PermissionDenied, "This workload cannot invoke this operation."), (error.Code, error.Message));
        }
        Assert.Empty(capture.Commands);
    }

    // A remote workload asserts only its role's channels; the authority survives the wire unchanged.
    [Theory]
    [InlineData(InvocationChannel.Api, true)] [InlineData(InvocationChannel.Mcp, false)]
    [InlineData(InvocationChannel.Browser, false)] [InlineData(InvocationChannel.Ai, false)]
    public void A_workload_asserts_only_its_policy_channels(InvocationChannel channel, bool allowed)
    {
        var caller = ForChannel(new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), TenantId = Guid.NewGuid(), ActorId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = Guid.NewGuid() } }, channel);
        caller.Validate();
        var delegated = Wire(caller);
        delegated.Validate();
        Assert.Equal(caller, delegated);
        var bound = Workloads.Remote(PlatformRole.Api);
        Assert.Equal(PlatformRole.Api, bound.Role);
        Assert.Equal(ChannelSet.Api, bound.Channels);
        Assert.Equal(allowed, bound.Channels.Contains(channel));
    }

    // A workload without assertion rights cannot supply actor authority.
    [Theory]
    [InlineData("origin")] [InlineData("agent")] [InlineData("client")] [InlineData("version")] [InlineData("address")] [InlineData("tool")]
    public async Task Nondelegating_workload_cannot_supply_provenance(string field)
    {
        var caller = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser } };
        caller = field switch
        {
            "origin" => caller with { Provenance = caller.Provenance with { Origin = InvocationChannel.Browser } }, "agent" => caller with { Provenance = caller.Provenance with { UserAgent = "browser" } },
            "client" => caller with { Provenance = caller.Provenance with { ClientName = "client" } }, "version" => caller with { Provenance = caller.Provenance with { ClientVersion = "1" } },
            "address" => caller with { Provenance = caller.Provenance with { NetworkAddress = "192.0.2.1" } }, _ => caller with { Provenance = caller.Provenance with { ToolInvocationId = Guid.NewGuid() } }
        };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Admit(new(new InvocationCaller(PlatformRole.Worker, AssertionKind.None, ChannelSet.None) { Remote = true }, caller)))).Code);
    }

    // Receipt validates provenance bounds. A Direct caller cannot assert run provenance.
    [Fact]
    public async Task Receipt_bounds_and_run_provenance_are_explicit()
    {
        var caller = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = Guid.NewGuid() } };
        foreach (var invalid in new[] { caller with { Provenance = caller.Provenance with { UserAgent = new string('x', 513) } }, caller with { Provenance = caller.Provenance with { ClientName = new string('x', 129) } },
            caller with { Provenance = caller.Provenance with { ClientVersion = new string('x', 65) } }, caller with { Provenance = caller.Provenance with { NetworkAddress = new string('x', 65) } },
            caller with { Provenance = caller.Provenance with { NetworkAddress = "not-an-ip" } }, caller with { Provenance = caller.Provenance with { ToolInvocationId = Guid.NewGuid() } } })
            Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() => Admit(new(Workloads.Remote(PlatformRole.Web), invalid)))).Code);
        var oversized = Wire(caller with { Provenance = caller.Provenance with { UserAgent = new string('x', 513) } });
        await Assert.ThrowsAsync<OperationFailure>(() => Admit(new(Workloads.Remote(PlatformRole.Web), oversized)));
        var run = caller with { Provenance = caller.Provenance with { Channel = InvocationChannel.Ai, RunId = Guid.NewGuid(), ToolInvocationId = Guid.NewGuid() } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Admit(new(Workloads.Remote(PlatformRole.Web), Wire(run))))).Code);
        Assert.Equal(InvocationPerformerKind.Agent, run.Provenance.PerformerKind);
        Assert.Throws<OperationFailure>(() => (run with { Provenance = run.Provenance with { ToolInvocationId = null } }).Validate());
    }

    // The publisher estimate includes every new retained string exactly once; provenance changes do not alter the continuity-bound continuation signature.
    [Fact]
    public void Retained_bytes_include_provenance_but_continuation_binding_does_not()
    {
        var caller = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = Guid.NewGuid() } };
        var annotated = caller with { Provenance = caller.Provenance with { UserAgent = "agent", ClientName = "name", ClientVersion = "v1", NetworkAddress = "192.0.2.1" } };
        var input = new SearchHistoryInput { Query = "term" };
        Assert.Equal(2 * (5 + 4 + 2 + 9), GatewayReadCompletedPublisher.EstimateBytes(annotated, input) - GatewayReadCompletedPublisher.EstimateBytes(caller, input));
        using var keys = new SecretEncryption("test", new Dictionary<string, byte[]> { ["test"] = RandomNumberGenerator.GetBytes(32) });
        var tokens = new GatewayContinuationTokens(keys, Corfedo.Testing.Execution.ActorOperation.Context(caller));
        var now = DateTimeOffset.UtcNow;
        var position = new ReadContinuation { Kind = ReadContinuationKind.Search, IssuedAt = now,
            ExpiresAt = now.AddMinutes(15), IntentHash = new byte[32], Position = [1, 2] };
        Assert.Equal(position.Position, new GatewayContinuationTokens(keys, Corfedo.Testing.Execution.ActorOperation.Context(annotated)).Validate(tokens.Create(position), now).Position);
    }


    // Invalid proxy configuration fails at startup; a remote workload takes its role's caller policy.
    [Fact]
    public void Trust_configuration_is_bounded()
    {
        Assert.Equal(new InvocationCaller(PlatformRole.Web, AssertionKind.Direct, ChannelSet.Browser) { Remote = true }, Workloads.Remote(PlatformRole.Web));
        Assert.False(Workloads.Remote(PlatformRole.Web).Channels.Contains(InvocationChannel.Api));
        Assert.Equal(new InvocationCaller(PlatformRole.AiExecutor, AssertionKind.RunBound, ChannelSet.Ai) { Remote = true }, Workloads.Remote(PlatformRole.AiExecutor));
        Assert.Equal(new InvocationCaller(PlatformRole.Integrations, AssertionKind.Direct, ChannelSet.Integration) { Remote = true },
            Workloads.Remote(PlatformRole.Integrations));
        Assert.Throws<ArgumentException>(() => Workloads.Remote(PlatformRole.Worker));
        foreach (var proxies in new[] { ["not-an-ip"], Enumerable.Repeat("127.0.0.1", 33).ToArray() })
            Assert.Throws<InvalidOperationException>(() => new Corfedo.Runtime.Hosting.HostingOptions
            {
                Mode = Corfedo.Runtime.Hosting.HostingMode.SingleTenant, PublicOrigin = new("https://corfedo.example/"), TrustedProxies = proxies
            }.Validate());
    }

    // A caller bypassing the application mapper still cannot send oversized provenance over authenticated gRPC; rejection precedes every product database command.
    [Fact]
    public async Task Grpc_receipt_checks_bounds_before_database_admission()
    {
        await using var f = await IdentityFixture.CreateAsync(); var capture = new DatabaseCommandCapture();
        var connection = await f.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register, connectionOverride: connection, interceptor: capture);
        var provenance = f.Authority.Provenance;
        foreach (var invalid in new[]
        {
            provenance with { UserAgent = new string('x', 513) }, provenance with { ClientName = new string('x', 129) },
            provenance with { ClientVersion = new string('x', 65) }, provenance with { NetworkAddress = "not-an-ip" },
            provenance with { Origin = (InvocationChannel)99 }
        })
        {
            capture.Reset();
            var error = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Remote.InvokeAsync(new GetTenantAccessRequest(),
                f.Authority with { Provenance = invalid }, TestContext.Current.CancellationToken));
            Assert.Equal(FailureCode.Unauthenticated, error.Code); Assert.Empty(capture.Commands);
        }
    }

    // Each channel's workload calls an operation exposed to it, so the authority itself is what the receipt rejects.
    [Theory]
    [InlineData(InvocationChannel.Browser)] [InlineData(InvocationChannel.Api)] [InlineData(InvocationChannel.Mcp)]
    public async Task Grpc_receipt_rejects_missing_or_unknown_security_fields_before_database_admission(InvocationChannel channel)
    {
        await using var f = await IdentityFixture.CreateAsync(); var capture = new DatabaseCommandCapture();
        var connection = await f.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register, connectionOverride: connection, channel: channel,
            interceptor: capture);
        var authority = ForChannel(f.Authority, channel);
        foreach (var invalid in new InvocationAuthority?[]
        {
            null, authority with { ActorId = Guid.Empty }, authority with { TenantId = Guid.Empty }, authority with { ContinuityId = Guid.Empty },
            authority with { ValidUntil = default }, authority with { Permissions = null! },
            authority with { Permissions = new() { Repository = (Corfedo.Contracts.Authorization.RepositoryPermissions)(1UL << 63) } },
            authority with { Selection = null! }, authority with { Selection = authority.Selection with { Repositories = null! } },
            authority with { Selection = authority.Selection with { Repositories = authority.Selection.Repositories with { Mode = (Corfedo.Contracts.Authorization.ResourceSelectionMode)99 } } },
            authority with { Provenance = null! }
        })
        {
            capture.Reset();
            var error = await Assert.ThrowsAsync<OperationFailure>(() => channel switch
            {
                InvocationChannel.Browser => transport.Remote.InvokeAsync(new GetTenantAccessRequest(), invalid!, TestContext.Current.CancellationToken).AsTask(),
                InvocationChannel.Api => transport.Remote.InvokeAsync(new LookupScopeNamesRequest { Prefix = "", Target = ScopeNameTarget.Repositories }, invalid!,
                    TestContext.Current.CancellationToken).AsTask(),
                _ => transport.Remote.InvokeAsync(new ListRepositoryChoicesRequest(), invalid!, TestContext.Current.CancellationToken).AsTask()
            });
            Assert.Equal(FailureCode.Unauthenticated, error.Code); Assert.Empty(capture.Commands);
        }
    }

    private static InvocationAuthority Wire(InvocationAuthority authority) => MessagePackSerializer.Deserialize<InvocationAuthority>(
        MessagePackSerializer.Serialize(authority, WireSerializer.Options, TestContext.Current.CancellationToken), WireSerializer.Options, TestContext.Current.CancellationToken);

    private static InvocationAuthority ForChannel(InvocationAuthority browser, InvocationChannel channel)
    {
        var caller = browser with { Provenance = browser.Provenance with { Channel = channel, Origin = channel } };
        if (channel == InvocationChannel.Ai)
            return caller with { Provenance = caller.Provenance with { RunId = Guid.NewGuid(), ToolInvocationId = Guid.NewGuid(), Origin = InvocationChannel.Browser } };
        return caller;
    }

    private static Task Admit(TrustedInvocation invocation) =>
        Corfedo.Testing.Execution.InvocationAdmission.AdmitAsync(Corfedo.Generated.Operations.Create(), invocation);
}
