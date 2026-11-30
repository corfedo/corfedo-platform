using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Transactions;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Host.Transport;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Composition;
using Corfedo.Testing.Transport;
using Corfedo.Troupe.Testing;
using Grpc.Net.Client;
using MessagePack;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Host.Tests.Transport;

[Operation("test.echo", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp)]
[RequiresActor]
[MessagePackObject]
public sealed record EchoRequest : IOperation<EchoResponse>
{
    [Key(0)] public required string Value { get; init; }
    [Key(1)] public required Guid RequestId { get; init; }
}
// A request of unbounded nesting, for the wire's object graph depth limit.
[Operation("test.nested", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp)]
[RequiresActor]
[MessagePackObject]
public sealed record NestedRequest : IOperation<NestedResponse>
{
    [Key(0)] public NestedValue? Inner { get; init; }
}
[MessagePackObject]
public sealed record NestedValue
{
    [Key(0)] public NestedValue? Inner { get; init; }
}
[MessagePackObject]
public sealed record NestedResponse;
[Operation("test.watch", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[MessagePackObject]
public sealed record WatchRequest : IStreamOperation<WatchItem>
{
    [Key(0)] public required string Value { get; init; }
    [Key(1)] public required Guid RequestId { get; init; }
}
[MessagePackObject]
public sealed record EchoResponse
{
    [Key(0)] public required string Value { get; init; }
    [Key(1)] public required Guid ScopeId { get; init; }
    [Key(2)] public required InvocationChannel Channel { get; init; }
}
[MessagePackObject]
public sealed record WatchItem
{
    [Key(0)] public required string Value { get; init; }
    [Key(1)] public required Guid ScopeId { get; init; }
}
[Operation("test.step", PlatformRole.Gateway)]
[RequiresActor]
public sealed record StepProbe : IOperationStep<Unit>;
public sealed class StepProbeHandler : IOperationHandler<StepProbe, Unit>
{
    public ValueTask<Unit> Handle(StepProbe operation, CancellationToken ct) => ValueTask.FromResult(new Unit());
}
public sealed class ProbeState
{
    public ConcurrentDictionary<Guid, string> Writes { get; } = new();
    public ConcurrentQueue<InvocationAuthority> Audit { get; } = new();
    public ConcurrentDictionary<Guid, bool> Scopes { get; } = new();
}
public sealed class ScopeProbe : IAsyncDisposable
{
    private readonly ProbeState _state;
    public Guid Id { get; } = Guid.NewGuid();
    public ScopeProbe(ProbeState state) { _state = state; _state.Scopes[Id] = false; }
    public ValueTask DisposeAsync() { if (Transaction.Current is not null) throw new InvalidOperationException("Transaction leaked into disposal."); _state.Scopes[Id] = true; return ValueTask.CompletedTask; }
}
// Fixture operations require only the actor, which the invocation context already carries.
public sealed class EchoHandler(ScopeProbe scope, ProbeState state, InvocationContext context, OperationAccess access) : IOperationHandler<EchoRequest, EchoResponse>
{
    public async ValueTask<EchoResponse> Handle(EchoRequest request, CancellationToken cancellationToken)
    {
        access.RecordActor();
        if (Transaction.Current is not null) throw new InvalidOperationException("Caller transaction leaked.");
        if (request.Value == "invalid") throw new OperationFailure(FailureCode.InvalidArgument, "Rejected fixture input.");
        if (request.Value == "ambiguous") throw new OperationFailure(FailureCode.AmbiguousRepository, "Several repositories match.") { Candidates = ["github.com/a/x", "github.com/b/x"] };
        if (request.Value == "crash") throw new InvalidOperationException("Private failure detail.");
        // Controlled failures exercise the production application/gRPC mapping without an engine or admission fixture.
        if (request.Value is nameof(FailureCode.ResourceExhausted) or nameof(FailureCode.DeadlineExceeded))
            throw new OperationFailure(Enum.Parse<FailureCode>(request.Value), "Bounded fixture failure.");
        if (request.Value == "wait") await Task.Delay(Timeout.Infinite, cancellationToken);
        if (request.Value == "slow") await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
        // A destination of another contract may leave out a value the caller requires.
        if (request.Value == "incomplete") return new() { Value = null!, ScopeId = scope.Id, Channel = context.Authority.Provenance.Channel };
        if (request.Value == "large") return new() { Value = new string('x', OperationMessages.MaximumBytes), ScopeId = scope.Id, Channel = context.Authority.Provenance.Channel };
        if (request.Value == "slow") return new() { Value = request.Value, ScopeId = scope.Id, Channel = context.Authority.Provenance.Channel };
        var value = state.Writes.GetOrAdd(request.RequestId, request.Value);
        if (value != request.Value) throw new OperationFailure(FailureCode.Conflict, "Idempotency key conflicts.");
        state.Audit.Enqueue(context.Authority);
        return new() { Value = value, ScopeId = scope.Id, Channel = context.Authority.Provenance.Channel };
    }
}
public sealed class NestedHandler(OperationAccess access) : IOperationHandler<NestedRequest, NestedResponse>
{
    public ValueTask<NestedResponse> Handle(NestedRequest request, CancellationToken cancellationToken)
    {
        access.RecordActor();
        return ValueTask.FromResult(new NestedResponse());
    }
}
public sealed class WatchHandler(ScopeProbe scope, InvocationContext context, OperationAccess access) : IStreamOperationHandler<WatchRequest, WatchItem>
{
    public async IAsyncEnumerable<WatchItem> Handle(WatchRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        access.RecordActor();
        if (Transaction.Current is not null) throw new InvalidOperationException("Caller transaction leaked.");
        if (request.Value == "invalid") throw new OperationFailure(FailureCode.InvalidArgument, "Rejected fixture input.");
        yield return new() { Value = context.Authority.Provenance.Channel.ToString(), ScopeId = scope.Id };
        if (request.Value == "wait") await Task.Delay(Timeout.Infinite, cancellationToken);
        while (request.Value == "tick")
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            yield return new() { Value = "tick", ScopeId = scope.Id };
        }
        if (request.Value == "late-error") throw new OperationFailure(FailureCode.Conflict, "Late stream failure.");
        if (request.Value == "incomplete") yield return new() { Value = null!, ScopeId = scope.Id };
        if (request.Value == "large") yield return new() { Value = new string('x', OperationMessages.MaximumBytes), ScopeId = scope.Id };
        if (request.Value == "crash") throw new InvalidOperationException("Private failure detail.");
        if (Transaction.Current is not null) throw new InvalidOperationException("Caller transaction leaked.");
        yield return new() { Value = request.Value, ScopeId = scope.Id };
    }
}

/// <summary>
/// A Gateway serving this assembly's test operations through the production operation endpoint over mutual TLS, with the workload credentials of
/// the <c>gateway</c> profile under the test CA. Its client presents the workload certificate of the caller's single-role profile.
/// </summary>
public sealed class TransportFixture : IAsyncDisposable
{
    public TestCertificates Certificates { get; } = new();
    private readonly string _files = Directory.CreateTempSubdirectory("corfedo-transport-").FullName;
    private WorkloadCredentials _credentials = null!;
    /// <summary>The caller's workload identity, and the role its calls state.</summary>
    public WorkloadIdentity Client { get; private set; } = null!;
    public PlatformRole Role { get; private set; }
    public WorkloadTrust Trust => App.Services.GetRequiredService<WorkloadTrust>();
    public ProbeState State { get; } = new();
    public InvocationAuthority Authority { get; } = Authorities.For(InvocationChannel.Browser);
    private HttpsTestServer _server = null!;
    public WebApplication App => _server.Application;
    public GrpcChannel Channel { get; private set; } = null!;
    public Uri Address { get; private set; } = null!;
    public OperationInvoker Invocation => App.Services.GetRequiredService<OperationInvoker>();
    public OperationMethods Methods => App.Services.GetRequiredService<OperationMethods>();
    public static InvocationCaller Sender { get; } = new(PlatformRole.Web, AssertionKind.Direct, ChannelSet.Browser);
    public IGateway Local => new LocalGateway(Invocation, Sender);
    public IGateway Remote => new RemoteGateway(new TestRoute(Channel, Client, Role, PlatformRole.Gateway), Methods);
    public IGateway Gateway(bool remote) => remote ? Remote : Local;

    // The test assembly's catalogue with only its own handlers; the generated catalogue also covers referenced production operations.
    private static void Operations(IServiceCollection services, HostedOwners roles, ProbeState state)
    {
        var generated = new ServiceCollection();
        Corfedo.Testing.Execution.TestCatalogue.Register(generated, roles, Corfedo.Generated.Operations.AddCatalogue, Corfedo.Generated.Operations.AddHandlers);
        foreach (var service in generated.Where(x => x.ImplementationType?.Assembly == typeof(EchoRequest).Assembly)) services.Add(service);
        services.AddSingleton(roles).AddSingleton(Corfedo.Generated.Operations.Create()).AddSingleton(Corfedo.Generated.Operations.Methods()).AddSingleton(state)
            .AddScoped<ScopeProbe>();
    }

    /// <summary>Starts a Gateway called by <paramref name="workload"/> (default Web) with the workload certificate of its profile.</summary>
    public static Task<TransportFixture> StartAsync(PlatformRole workload = PlatformRole.Web) => StartAsync(null, workload);

    /// <summary>Starts a Gateway whose operations are bounded by the given admission.</summary>
    public static Task<TransportFixture> StartAsync(GatewayAdmission admission) => StartAsync(admission, PlatformRole.Web);

    private static async Task<TransportFixture> StartAsync(GatewayAdmission? admission, PlatformRole workload)
    {
        var fixture = new TransportFixture { Role = workload };
        var authorities = Path.Combine(fixture._files, "ca.crt");
        File.WriteAllText(authorities, fixture.Certificates.Root.ExportCertificatePem());
        using (var gateway = fixture.Certificates.IssueProfile("gateway"))
            TestCertificates.WritePem(gateway, Path.Combine(fixture._files, "workload.crt"), Path.Combine(fixture._files, "workload.key"));
        fixture._credentials = new WorkloadCredentials(new()
        {
            TrustDomain = TestCertificates.TrustDomain, CertificateAuthorities = authorities, Certificate = Path.Combine(fixture._files, "workload.crt"),
            Key = Path.Combine(fixture._files, "workload.key"), ServedProfile = "gateway"
        }, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadCredentials>.Instance);
        var profile = PlatformRoles.Name(workload);
        fixture.Client = new(fixture.Certificates.IssueProfile(profile), [], TestCertificates.TrustDomain, profile);
        var trust = new WorkloadTrust(fixture._credentials, Corfedo.Host.Composition.PlatformProfiles.Roles, WorkloadCallerAuthentication.Certificate,
            new InvocationLifetimeOptions(), TimeProvider.System);
        fixture._server = await HttpsTestServer.StartAsync(fixture.Certificates, certificate => trust.AdmitsConnection(certificate, []),
            // Invocation is composed; the database is configured and never contacted.
            builder => ComponentHost.Compose<OperationInvocation>(builder, new Dictionary<string, string?> { ["ConnectionStrings:Corfedo"] = "Host=localhost;Database=corfedo" },
                services =>
                {
                    services.AddSingleton(trust);
                    OperationEndpoint.Register(services);
                    Operations(services, new([PlatformRole.Gateway]), fixture.State);
                },
                overrides: admission is null ? null
                    : composed => composed.ReplaceForTest<GatewayAdmission>(ComponentHost.Owner, ServiceDescriptor.Singleton(admission))), app =>
            {
                // The test server is the internal listener: every call is an operation call.
                app.UseWhen(OperationEndpoint.IsOperation, branch => branch.Use(OperationEndpoint.AdmitCallerAsync));
                app.MapGrpcService<OperationEndpoint>();
            });
        fixture.Address = fixture._server.Address;
        fixture.Channel = WorkloadCalls.Channel(fixture.Address, fixture.Client, fixture.Certificates.Root);
        return fixture;
    }

    public async ValueTask DisposeAsync()
    {
        Channel?.Dispose();
        if (_server is not null) await _server.DisposeAsync();
        _credentials?.Dispose();
        Client?.Certificate.Dispose();
        Certificates.Dispose();
        Directory.Delete(_files, true);
    }
}

public static class Authorities
{
    /// <summary>A browser authority for a stream of up to five minutes.</summary>
    public static InvocationAuthority Stream() => For(InvocationChannel.Browser) with { ValidUntil = DateTimeOffset.UtcNow.AddMinutes(5) };

    public static InvocationAuthority For(InvocationChannel channel) => new()
    {
        Selection = ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = DelegatedPermissions.ActiveAll,
        ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
        Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = channel, Origin = channel }
    };
}
