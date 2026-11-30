using System.Collections.Concurrent;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Transport;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Host.Tests.Transport;

/// <summary>Workload authentication over the production listener and channels: topologies, renewal, CA rotation and token expiry.</summary>
[Trait("Category", "Integration")]
public sealed class WorkloadTransportTests
{
    private static readonly Dictionary<string, string?> Token = new() { [WorkloadSettingKeys.CallerAuthentication] = nameof(WorkloadCallerAuthentication.Token) };
    private static readonly Dictionary<string, string?> Protected = new() { [WorkloadSettingKeys.TransportProtectedExternally] = "true" };
    private static readonly Dictionary<string, string?> FastRechecks = new() { ["Invocation:StreamRevalidationCadence"] = "00:00:01" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EchoRequest Echo(string value = "hello") => new() { Value = value, RequestId = Guid.NewGuid() };

    [Fact]
    public async Task Direct_mutual_tls_admits_the_callers_profile_role()
    {
        await using var world = await WorkloadWorld.StartAsync();
        Assert.Equal("hello", (await world.Gateway.InvokeAsync(Echo(), world.Authority, Ct)).Value);
    }

    // A load balancer that re-encrypts presents no client certificate: the receiver authenticates by token alone.
    [Fact]
    public async Task Token_authentication_over_tls_needs_no_client_certificate()
    {
        await using var world = await WorkloadWorld.StartAsync(Token);
        Assert.Equal("hello", (await world.Gateway.InvokeAsync(Echo(), world.Authority, Ct)).Value);
        using var channel = GrpcChannel.ForAddress(world.Address, new()
        {
            HttpHandler = new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } }, DisposeHttpClient = true
        });
        var methods = world.Receiver.Services.GetRequiredService<OperationMethods>();
        var route = new TestRoute(channel, world.Files.WorkloadIdentity("web"), PlatformRole.Web, PlatformRole.Gateway);
        Assert.Equal("hello", (await new RemoteGateway(route, methods).InvokeAsync(Echo(), world.Authority, Ct)).Value);
    }

    // A service mesh carries plaintext HTTP/2 between sidecars; both ends declare that the hop is protected.
    [Fact]
    public async Task A_protected_plaintext_hop_carries_token_authenticated_calls()
    {
        await using var world = await WorkloadWorld.StartAsync(Token.Concat(Protected).ToDictionary(), Protected, scheme: "http");
        Assert.Equal("hello", (await world.Gateway.InvokeAsync(Echo(), world.Authority, Ct)).Value);
    }

    [Fact]
    public async Task Plaintext_without_declared_protection_and_certificates_without_tls_fail_startup()
    {
        var listener = await Assert.ThrowsAnyAsync<Exception>(() => WorkloadWorld.StartAsync(Token, scheme: "http", startCaller: false));
        Assert.Contains(WorkloadSettingKeys.TransportProtectedExternally, Message(listener));
        var certificate = await Assert.ThrowsAnyAsync<Exception>(() => WorkloadWorld.StartAsync(Protected, scheme: "http", startCaller: false));
        Assert.Contains($"{WorkloadSettingKeys.CallerAuthentication} Token", Message(certificate));
        await using var world = await WorkloadWorld.StartAsync(Token.Concat(Protected).ToDictionary(), scheme: "http", startCaller: false);
        var caller = await Assert.ThrowsAnyAsync<Exception>(() => world.StartCallerAsync(scheme: "http"));
        Assert.Contains($"requires {WorkloadSettingKeys.TransportProtectedExternally} true", Message(caller));
    }

    // Certificates issued through an intermediate CA carry it in their files: handshakes in both directions, tokens and stream re-checks chain
    // through it to the bundle, which holds only the root.
    [Theory]
    [InlineData(nameof(WorkloadCallerAuthentication.Certificate))]
    [InlineData(nameof(WorkloadCallerAuthentication.Token))]
    public async Task Certificates_issued_through_an_intermediate_authenticate_calls_and_streams(string authentication)
    {
        var settings = new Dictionary<string, string?>(FastRechecks) { [WorkloadSettingKeys.CallerAuthentication] = authentication };
        await using var world = await WorkloadWorld.StartAsync(settings, startCaller: false);
        using var certificates = new TestCertificates();
        using var intermediate = certificates.IssueIntermediate();
        using (world.Renew("gateway", intermediate: intermediate)) world.ReceiverCredentials.Poll();
        using (world.Renew("web", intermediate: intermediate)) { }
        await world.StartCallerAsync();
        Assert.Equal("hello", (await world.Gateway.InvokeAsync(Echo(), world.Authority, Ct)).Value);
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var stream = world.Gateway.StreamAsync(new WatchRequest { Value = "wait", RequestId = Guid.NewGuid() }, Authorities.Stream(), watching.Token)
            .GetAsyncEnumerator(watching.Token);
        Assert.True(await stream.MoveNextAsync());
        var next = stream.MoveNextAsync().AsTask();
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.False(next.IsCompleted, next.IsFaulted ? next.Exception!.ToString() : "the stream ended");
        await watching.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    // Caller and receiver must agree on every profile's roles; a caller whose profile declarations differ is refused before the body is read.
    [Fact]
    public async Task A_caller_with_other_profile_declarations_is_refused()
    {
        await using var world = await WorkloadWorld.StartAsync();
        var methods = world.Receiver.Services.GetRequiredService<OperationMethods>();
        var widened = new OperationMethods(Corfedo.Generated.Operations.SchemaHash, methods.Methods)
            .WithProfiles(Corfedo.Host.Composition.PlatformProfiles.Declared.Select(profile =>
                (profile.Name, profile.Name == "web" ? profile.Roles.Append("api") : profile.Roles.AsEnumerable())));
        Assert.NotEqual(methods.SchemaHash, widened.SchemaHash);
        using var channel = WorkloadCalls.Channel(world.Address, world.Files.WorkloadIdentity("web"), world.Root);
        var route = new TestRoute(channel, world.Files.WorkloadIdentity("web"), PlatformRole.Web, PlatformRole.Gateway);
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await new RemoteGateway(route, widened).InvokeAsync(Echo(), world.Authority, Ct));
        Assert.Equal(FailureCode.Unavailable, failure.Code);
        Assert.Equal("hello", (await new RemoteGateway(route, methods).InvokeAsync(Echo(), world.Authority, Ct)).Value);
    }

    // Renewal retires the caller's channel generation: calls in flight finish on it, new calls use the new certificate, and none fails the
    // certificate binding. A stream on the retired generation moves to the new one and outlives the old certificate.
    [Fact]
    public async Task Renewal_under_load_moves_calls_and_streams_to_the_new_certificate_without_failures()
    {
        await using var world = await WorkloadWorld.StartAsync(FastRechecks);
        using (world.Renew("web", notAfter: DateTimeOffset.UtcNow.AddSeconds(8))) world.CallerCredentials.Poll();
        var failures = new ConcurrentQueue<Exception>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var calls = 0;
        var load = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { await world.Gateway.InvokeAsync(Echo("slow"), world.Authority, Ct); Interlocked.Increment(ref calls); }
                catch (Exception error) { failures.Enqueue(error); }
            }
        }, Ct)).ToArray();
        var stream = world.Gateway.StreamAsync(new WatchRequest { Value = "wait", RequestId = Guid.NewGuid() }, Authorities.Stream(), Ct).GetAsyncEnumerator(Ct);
        Assert.True(await stream.MoveNextAsync());
        await Task.Delay(500, Ct);
        using (world.Renew("web")) world.CallerCredentials.Poll();
        var moved = await Assert.ThrowsAsync<OperationFailure>(async () => await stream.MoveNextAsync());
        Assert.True(RemoteStreamEnds.ReopensAtOnce(moved), moved.Message);
        await stream.DisposeAsync();
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var reopened = world.Gateway.StreamAsync(new WatchRequest { Value = "wait", RequestId = Guid.NewGuid() }, Authorities.Stream(), watching.Token)
            .GetAsyncEnumerator(watching.Token);
        Assert.True(await reopened.MoveNextAsync());
        var next = reopened.MoveNextAsync().AsTask();
        // The old certificate expires and the receiver re-checks every second; the moved stream is not ended.
        await Task.Delay(TimeSpan.FromSeconds(10), Ct);
        Assert.False(next.IsCompleted, next.IsFaulted ? next.Exception!.ToString() : "the stream ended");
        await watching.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
        await stop.CancelAsync();
        await Task.WhenAll(load);
        Assert.Empty(failures);
        Assert.True(calls > 16, $"{calls} calls");
    }

    [Fact]
    public async Task Ca_rotation_with_calls_and_streams_in_flight_fails_no_call()
    {
        await using var world = await WorkloadWorld.StartAsync(FastRechecks);
        using var replacement = new TestCertificates(freshAuthority: true);
        var failures = new ConcurrentQueue<Exception>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var load = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { await world.Gateway.InvokeAsync(Echo("slow"), world.Authority, Ct); }
                catch (Exception error) { failures.Enqueue(error); }
            }
        }, Ct)).ToArray();
        var reopens = 0;
        var watching = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await foreach (var _ in world.Gateway.StreamAsync(new WatchRequest { Value = "tick", RequestId = Guid.NewGuid() }, Authorities.Stream(), stop.Token)) { }
                }
                catch (OperationFailure failure) when (RemoteStreamEnds.ReopensAtOnce(failure)) { Interlocked.Increment(ref reopens); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception error) { failures.Enqueue(error); }
            }
        }, Ct);
        var original = world.Root;
        world.Trust(original, replacement.Root);
        world.CallerCredentials.Poll();
        world.ReceiverCredentials.Poll();
        await Task.Delay(500, Ct);
        using (world.Renew("gateway", replacement)) world.ReceiverCredentials.Poll();
        using (world.Renew("web", replacement)) world.CallerCredentials.Poll();
        await Task.Delay(500, Ct);
        world.Trust(replacement.Root);
        // The caller retires the generations that trusted the removed CA before the receiver stops trusting it.
        world.CallerCredentials.Poll();
        await Task.Delay(400, Ct);
        world.ReceiverCredentials.Poll();
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        await stop.CancelAsync();
        await Task.WhenAll([.. load, watching]).WaitAsync(Ct);
        Assert.Empty(failures);
        Assert.True(reopens >= 2, $"{reopens} stream moves");
        Assert.Equal("hello", (await world.Gateway.InvokeAsync(Echo(), world.Authority, Ct)).Value);
    }

    // A stolen key is cut off by replacing the bundle: new calls on an open connection fail, and a running stream ends within poll plus cadence.
    [Fact]
    public async Task Emergency_ca_replacement_rejects_the_old_identity_on_open_connections_and_streams()
    {
        await using var world = await WorkloadWorld.StartAsync(FastRechecks);
        Assert.Equal("hello", (await world.Gateway.InvokeAsync(Echo(), world.Authority, Ct)).Value);
        await using var stream = world.Gateway.StreamAsync(new WatchRequest { Value = "wait", RequestId = Guid.NewGuid() }, Authorities.Stream(), Ct).GetAsyncEnumerator(Ct);
        Assert.True(await stream.MoveNextAsync());
        using var replacement = new TestCertificates(freshAuthority: true);
        world.Trust(replacement.Root);
        world.ReceiverCredentials.Poll();
        var started = DateTime.UtcNow;
        var ended = await Assert.ThrowsAsync<OperationFailure>(async () => await stream.MoveNextAsync());
        Assert.Equal(FailureCode.Unauthenticated, ended.Code);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(async () => await world.Gateway.InvokeAsync(Echo(), world.Authority, Ct))).Code);
    }

    // With token authentication a stream ends at its token's expiry, not at the next re-check, whether idle or producing; it reopens with a
    // fresh token.
    [Theory]
    [InlineData("wait")]
    [InlineData("tick")]
    public async Task With_token_authentication_a_stream_ends_at_its_token_expiry(string mode)
    {
        await using var world = await WorkloadWorld.StartAsync(Token, startCaller: false);
        var methods = world.Receiver.Services.GetRequiredService<OperationMethods>();
        var identity = world.Files.WorkloadIdentity("web");
        using var channel = WorkloadCalls.Channel(world.Address, identity, world.Root);
        var started = DateTimeOffset.UtcNow;
        var expiring = new RemoteGateway(new FixedTokenRoute(channel, TestTokens.Create(identity, PlatformRole.Web, PlatformRole.Gateway, started, started.AddSeconds(3))), methods);
        var frames = 0;
        var ended = await Assert.ThrowsAsync<OperationFailure>(async () =>
        {
            await foreach (var _ in expiring.StreamAsync(new WatchRequest { Value = mode, RequestId = Guid.NewGuid() }, Authorities.Stream(), Ct)) frames++;
        });
        Assert.Equal((FailureCode.Unavailable, RemoteStreamEnds.TokenExpired), (ended.Code, ended.Message));
        var elapsed = DateTimeOffset.UtcNow - started;
        Assert.InRange(elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
        Assert.True(mode == "wait" ? frames == 1 : frames > 10, $"{frames} frames");
        var fresh = new RemoteGateway(new TestRoute(channel, identity, PlatformRole.Web, PlatformRole.Gateway), methods);
        await using var reopened = fresh.StreamAsync(new WatchRequest { Value = mode, RequestId = Guid.NewGuid() }, Authorities.Stream(), Ct).GetAsyncEnumerator(Ct);
        Assert.True(await reopened.MoveNextAsync());
    }

    private static string Message(Exception error) => error is AggregateException aggregate ? string.Join(" ", aggregate.InnerExceptions.Select(Message))
        : error.Message + (error.InnerException is { } inner ? " " + Message(inner) : "");

    private sealed class FixedTokenRoute(GrpcChannel channel, string token) : IRemoteRoute
    {
        private readonly Grpc.Core.CallInvoker _invoker = channel.CreateCallInvoker();
        public RemoteLease Acquire() => new(_invoker, token, CancellationToken.None, () => { });
    }
}
