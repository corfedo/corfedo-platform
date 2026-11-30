using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Transactions;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Transport;
using Grpc.Core;
using Grpc.Net.Client;
using MessagePack;

namespace Corfedo.Host.Tests.Transport;

[Trait("Category", "Integration")]
public class TransportTests
{
    // Both destination transports preserve typed overload and deadline failures, without writing a successful result or retaining the invocation scope.
    [Theory]
    [InlineData(false, FailureCode.ResourceExhausted)] [InlineData(true, FailureCode.ResourceExhausted)]
    [InlineData(false, FailureCode.DeadlineExceeded)] [InlineData(true, FailureCode.DeadlineExceeded)]
    public async Task Execution_limit_errors_have_local_and_grpc_parity(bool remote, FailureCode code)
    {
        await using var fixture = await TransportFixture.StartAsync();
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Gateway(remote).InvokeAsync(
            new EchoRequest { Value = code.ToString(), RequestId = Guid.NewGuid() }, fixture.Authority, Ct));
        Assert.Equal(code, failure.Code); Assert.Equal("Bounded fixture failure.", failure.Message);
        Assert.Empty(fixture.State.Writes);
        await Eventual.UntilAsync(() => Task.FromResult(fixture.State.Scopes.Values.All(x => x)), "limited scope disposal");
    }

    // A full Gateway admission queue rejects local and remote calls alike, before the handler runs.
    [Fact]
    public async Task Full_gateway_admission_rejects_local_and_remote_calls_alike()
    {
        await using var fixture = await TransportFixture.StartAsync(new GatewayAdmission(1));
        using var hold = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var held = Enumerable.Range(0, 1 + 8).Select(_ => fixture.Local.InvokeAsync(
            new EchoRequest { Value = "wait", RequestId = Guid.NewGuid() }, fixture.Authority, hold.Token).AsTask()).ToArray();
        await Eventual.UntilAsync(() => Task.FromResult(fixture.State.Scopes.Count == 1), "one admitted call");
        var local = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Local.InvokeAsync(
            new EchoRequest { Value = "value", RequestId = Guid.NewGuid() }, fixture.Authority, Ct));
        var remote = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(
            new EchoRequest { Value = "value", RequestId = Guid.NewGuid() }, fixture.Authority, Ct));
        Assert.Equal((FailureCode.ResourceExhausted, local.Message), (remote.Code, remote.Message));
        Assert.Equal(FailureCode.ResourceExhausted, local.Code);
        Assert.Single(fixture.State.Scopes);
        await hold.CancelAsync();
        foreach (var call in held) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unary_preserves_results_validation_idempotency_authority_and_disposes_scope(bool remote)
    {
        await using var fixture = await TransportFixture.StartAsync();
        var gateway = fixture.Gateway(remote);
        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var request = new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() };
        var first = await gateway.InvokeAsync(request, fixture.Authority, Ct);
        var second = await gateway.InvokeAsync(request, fixture.Authority, Ct);
        Assert.Equal("hello", first.Value); Assert.Equal(first.Value, second.Value);
        Assert.NotEqual(first.ScopeId, second.ScopeId);
        Assert.Single(fixture.State.Writes);
        Assert.All(fixture.State.Audit, authority => Assert.Equal(fixture.Authority, authority));
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request with { Value = "different" }, fixture.Authority, Ct))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request with { Value = "invalid" }, fixture.Authority, Ct))).Code);
        await Eventual.UntilAsync(() => Task.FromResult(fixture.State.Scopes.Values.All(x => x)), "unary scope disposal");
        Assert.NotNull(Transaction.Current);
    }

    // The remote client rebuilds exactly the destination's failure, candidates included.
    [Fact]
    public async Task Failures_and_candidates_have_local_and_remote_parity()
    {
        await using var fixture = await TransportFixture.StartAsync();
        foreach (var value in new[] { "ambiguous", "invalid" })
        {
            var request = new EchoRequest { Value = value, RequestId = Guid.NewGuid() };
            var local = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Local.InvokeAsync(request, fixture.Authority, Ct));
            var remote = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(request, fixture.Authority, Ct));
            Assert.Equal(local.Code, remote.Code);
            Assert.Equal(local.Candidates, remote.Candidates);
            Assert.Equal(local.Message, remote.Message);
        }
        var ambiguous = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(
            new EchoRequest { Value = "ambiguous", RequestId = Guid.NewGuid() }, fixture.Authority, Ct));
        Assert.Equal(["github.com/a/x", "github.com/b/x"], ambiguous.Candidates);
    }

    // The invoker checks a request's presence and maps unexpected exceptions to internal failures that never expose their message, so
    // in-process and remote calls fail alike. The message size bound is the transport's: gRPC rejects an oversized remote request, result or
    // stream item, and the remote client reads it as the same failure.
    [Fact]
    public async Task Presence_and_unexpected_failures_have_local_and_remote_parity_and_remote_messages_are_bounded()
    {
        await using var fixture = await TransportFixture.StartAsync();
        foreach (var (value, code) in new (string Value, FailureCode Code)[] { (null!, FailureCode.InvalidArgument), ("crash", FailureCode.Internal) })
        {
            var request = new EchoRequest { Value = value, RequestId = Guid.NewGuid() };
            var local = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Local.InvokeAsync(request, fixture.Authority, Ct));
            var remote = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(request, fixture.Authority, Ct));
            Assert.Equal(code, local.Code);
            Assert.Equal((local.Code, local.Message), (remote.Code, remote.Message));
            Assert.DoesNotContain("Private", local.Message);
        }
        var crashes = new List<(FailureCode, string)>();
        foreach (var remote in new[] { false, true })
            crashes.Add(await StreamFailureAsync(fixture, remote, "crash"));
        Assert.Equal(FailureCode.Internal, crashes[0].Item1);
        Assert.Equal(crashes[0], crashes[1]);
        var tooLarge = (OperationMessages.TooLarge().Code, OperationMessages.TooLarge().Message);
        foreach (var value in new[] { new string('x', OperationMessages.MaximumBytes), "large" })
        {
            var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(
                new EchoRequest { Value = value, RequestId = Guid.NewGuid() }, fixture.Authority, Ct));
            Assert.Equal(tooLarge, (failure.Code, failure.Message));
        }
        Assert.Equal(tooLarge, await StreamFailureAsync(fixture, remote: true, "large"));
    }

    private static async Task<(FailureCode, string)> StreamFailureAsync(TransportFixture fixture, bool remote, string value)
    {
        var frames = new List<string>();
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () =>
        {
            await foreach (var frame in fixture.Gateway(remote).StreamAsync(new WatchRequest { Value = value, RequestId = Guid.NewGuid() }, fixture.Authority, Ct))
                frames.Add(frame.Value);
        });
        Assert.Equal(["Browser"], frames);
        return (failure.Code, failure.Message);
    }

    // A result or stream item without a required value comes from a destination whose contract differs from the caller's.
    [Fact]
    public async Task Results_missing_a_required_value_fail_as_incomplete()
    {
        await using var fixture = await TransportFixture.StartAsync();
        var unary = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(
            new EchoRequest { Value = "incomplete", RequestId = Guid.NewGuid() }, fixture.Authority, Ct));
        Assert.Equal((FailureCode.Internal, "The destination returned an incomplete result."), (unary.Code, unary.Message));
        var frames = new List<WatchItem>();
        var stream = await Assert.ThrowsAsync<OperationFailure>(async () =>
        {
            await foreach (var frame in fixture.Remote.StreamAsync(new WatchRequest { Value = "incomplete", RequestId = Guid.NewGuid() }, fixture.Authority, Ct))
                frames.Add(frame);
        });
        Assert.Equal((FailureCode.Internal, "The destination returned an incomplete result."), (stream.Code, stream.Message));
        Assert.Equal(["Browser"], frames.Select(x => x.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stream_keeps_one_scope_until_enumeration_ends_and_suppresses_caller_transaction(bool remote)
    {
        await using var fixture = await TransportFixture.StartAsync();
        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var frames = new List<WatchItem>();
        await foreach (var frame in fixture.Gateway(remote).StreamAsync(new WatchRequest { Value = "hello", RequestId = Guid.NewGuid() }, fixture.Authority, Ct))
            frames.Add(frame);
        Assert.Equal(["Browser", "hello"], frames.Select(x => x.Value));
        Assert.Equal(frames[0].ScopeId, frames[1].ScopeId);
        Assert.NotNull(Transaction.Current);
        await Eventual.UntilAsync(() => Task.FromResult(fixture.State.Scopes.Values.All(x => x)), "stream scope disposal");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stream_cancellation_and_early_disposal_release_destination_scope(bool remote)
    {
        await using var fixture = await TransportFixture.StartAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (var stream = fixture.Gateway(remote).StreamAsync(new WatchRequest { Value = "wait", RequestId = Guid.NewGuid() }, fixture.Authority, cancellation.Token)
            .GetAsyncEnumerator(Ct))
        {
            Assert.True(await stream.MoveNextAsync());
            Assert.False(fixture.State.Scopes[stream.Current.ScopeId]);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.MoveNextAsync());
        }
        await Eventual.UntilAsync(() => Task.FromResult(fixture.State.Scopes.Values.All(x => x)), "cancelled stream scope disposal");
        await using (var stream = fixture.Gateway(remote).StreamAsync(new WatchRequest { Value = "wait", RequestId = Guid.NewGuid() }, fixture.Authority, Ct)
            .GetAsyncEnumerator(Ct))
            Assert.True(await stream.MoveNextAsync());
        await Eventual.UntilAsync(() => Task.FromResult(fixture.State.Scopes.Values.All(x => x)), "abandoned stream scope disposal");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unary_cancellation_and_late_stream_errors_preserve_failure_semantics(bool remote)
    {
        await using var fixture = await TransportFixture.StartAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = fixture.Gateway(remote).InvokeAsync(new EchoRequest { Value = "wait", RequestId = Guid.NewGuid() }, fixture.Authority, cancellation.Token).AsTask();
        await Eventual.UntilAsync(() => Task.FromResult(fixture.State.Scopes.Count == 1), "destination to start");
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        await using var stream = fixture.Gateway(remote).StreamAsync(new WatchRequest { Value = "late-error", RequestId = Guid.NewGuid() }, fixture.Authority, Ct).GetAsyncEnumerator(Ct);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await stream.MoveNextAsync())).Code);
        await Eventual.UntilAsync(() => Task.FromResult(fixture.State.Scopes.Values.All(x => x)), "failed scopes disposal");
    }

    // A role that sends no invocations is no caller role of a workload token, and a client certificate without a workload identity fails the
    // handshake.
    [Fact]
    public async Task Mutual_tls_rejects_unknown_certificates_and_roles_that_send_no_invocations()
    {
        await using var fixture = await TransportFixture.StartAsync(PlatformRole.Gateway);
        var request = new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() };
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(request, fixture.Authority, Ct))).Code);
        using var unknown = fixture.Certificates.Issue("unknown", false);
        using var channel = WorkloadCalls.Channel(fixture.Address, new(unknown, [], TestCertificates.TrustDomain, "web"), fixture.Certificates.Root);
        using var web = fixture.Certificates.IssueProfile("web");
        await Assert.ThrowsAsync<OperationFailure>(async () => await new RemoteGateway(
            new TestRoute(channel, new(web, [], TestCertificates.TrustDomain, "web"), PlatformRole.Web, PlatformRole.Gateway), fixture.Methods).InvokeAsync(request, fixture.Authority, Ct));
        Assert.Empty(fixture.State.Writes);
    }

    // A workload's certificate asserts exactly its caller policy's channels: the API's certificate asserts the Api channel only.
    [Fact]
    public async Task A_workload_certificate_asserts_only_its_policy_channels()
    {
        await using var fixture = await TransportFixture.StartAsync(PlatformRole.Api);
        Assert.Equal(InvocationChannel.Api, (await fixture.Remote.InvokeAsync(new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() },
            Authorities.For(InvocationChannel.Api), Ct)).Channel);
        foreach (var other in new[] { InvocationChannel.Mcp, InvocationChannel.Browser })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(
                new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() }, Authorities.For(other), Ct))).Code);
        // The watch operation is exposed to Browser only.
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
        {
            await foreach (var _ in fixture.Remote.StreamAsync(new WatchRequest { Value = "hello", RequestId = Guid.NewGuid() }, Authorities.For(InvocationChannel.Api), Ct)) { }
        })).Code);
    }

    [Fact]
    public async Task Remote_failure_does_not_execute_a_local_handler()
    {
        await using var fixture = await TransportFixture.StartAsync();
        await fixture.App.StopAsync(Ct);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Remote.InvokeAsync(
            new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() }, fixture.Authority, timeout.Token));
        Assert.Equal(FailureCode.Unavailable, error.Code);
        Assert.Empty(fixture.State.Writes);
        Assert.Empty(fixture.State.Scopes);
    }

    // Operations without a gRPC method fail closed on the client as they do in process; unknown method names are UNIMPLEMENTED.
    [Fact]
    public async Task Unexposed_and_unknown_operations_fail_closed()
    {
        await using var fixture = await TransportFixture.StartAsync();
        foreach (var gateway in new[] { fixture.Local, fixture.Remote })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new StepProbe(), fixture.Authority, Ct))).Code);
        Assert.Equal(StatusCode.Unimplemented, (await Assert.ThrowsAsync<RpcException>(() =>
            Raw(fixture, "test.unknown", Payload(fixture.Authority, (ref MessagePackWriter w) => w.WriteNil())))).StatusCode);
        Assert.Equal(FailureCode.Unavailable, OperationFailures.ToApplication(new RpcException(new Status(StatusCode.Unimplemented, ""))).Code);
    }

    // Concurrent streams opening a connection share its validated client certificate; every one is admitted.
    [Fact]
    public async Task Concurrent_first_calls_on_new_connections_are_admitted()
    {
        await using var fixture = await TransportFixture.StartAsync();
        for (var i = 0; i < 100; i++)
        {
            using var channel = WorkloadCalls.Channel(fixture.Address, fixture.Client, fixture.Certificates.Root);
            var gateway = new RemoteGateway(new TestRoute(channel, fixture.Client, fixture.Role, PlatformRole.Gateway), fixture.Methods);
            await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
                gateway.InvokeAsync(new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() }, fixture.Authority, Ct).AsTask()));
        }
    }

    // Hostile payloads are rejected with invalid_argument before any handler runs; a different wire schema is rejected before the body is read.
    [Fact]
    public async Task Hostile_payloads_and_schema_mismatch_fail_closed()
    {
        await using var fixture = await TransportFixture.StartAsync();
        var echo = Payload(fixture.Authority, (ref MessagePackWriter w) => { w.WriteArrayHeader(2); w.Write("hello"); MessagePackSerializer.Serialize(ref w, Guid.NewGuid(), WireSerializer.Options); });
        Assert.Equal("hello", MessagePackSerializer.Deserialize<EchoResponse>(await Raw(fixture, "test.echo", echo), WireSerializer.Options, Ct).Value);

        var hostile = new Dictionary<string, (string Method, byte[] Payload)>
        {
            ["truncated"] = ("test.echo", echo[..^3]),
            ["trailing bytes"] = ("test.echo", [.. echo, 0xc0]),
            ["missing array"] = ("test.echo", Bytes((ref MessagePackWriter w) => w.Write("hello"))),
            ["array length claim"] = ("test.echo", Payload(fixture.Authority, (ref MessagePackWriter w) => w.WriteArrayHeader(int.MaxValue))),
            ["string length claim"] = ("test.echo", Payload(fixture.Authority, (ref MessagePackWriter w) => { w.WriteArrayHeader(2); w.WriteRaw([0xdb, 0x7f, 0xff, 0xff, 0xff]); })),
            ["invalid utf-8"] = ("test.echo", Payload(fixture.Authority, (ref MessagePackWriter w) => { w.WriteArrayHeader(2); w.WriteRaw([0xa1, 0xff]); MessagePackSerializer.Serialize(ref w, Guid.NewGuid(), WireSerializer.Options); })),
            ["null required member"] = ("test.echo", Payload(fixture.Authority, (ref MessagePackWriter w) => { w.WriteArrayHeader(2); w.WriteNil(); MessagePackSerializer.Serialize(ref w, Guid.NewGuid(), WireSerializer.Options); })),
            ["null payload"] = ("test.echo", Payload(fixture.Authority, (ref MessagePackWriter w) => w.WriteNil())),
            ["depth beyond limit"] = ("test.nested", Payload(fixture.Authority, (ref MessagePackWriter w) => MessagePackSerializer.Serialize(ref w,
                new NestedRequest { Inner = Nested(WireSerializer.MaximumObjectGraphDepth) },
                MessagePackSerializerOptions.Standard.WithResolver(WireSerializer.Options.Resolver))))
        };
        foreach (var (name, (method, payload)) in hostile)
        {
            var error = await Assert.ThrowsAsync<RpcException>(() => Raw(fixture, method, payload));
            Assert.True(error.StatusCode == StatusCode.InvalidArgument, name);
            Assert.Equal(FailureCode.InvalidArgument, OperationFailures.ToApplication(error).Code);
        }
        foreach (var schema in new[] { "other", null })
            Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(() => Raw(fixture, "test.echo", echo, schema))).StatusCode);
        var mismatched = new RemoteGateway(new TestRoute(fixture.Channel, fixture.Client, fixture.Role, PlatformRole.Gateway),
            new OperationMethods("other", fixture.Methods.Methods));
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(async () => await mismatched.InvokeAsync(
            new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() }, fixture.Authority, Ct))).Code);
        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(() => Raw(fixture, "test.echo",
            Payload(fixture.Authority, (ref MessagePackWriter w) => { w.WriteArrayHeader(2); w.Write(new string('x', OperationMessages.MaximumBytes)); })))).StatusCode);
        Assert.Single(fixture.State.Writes);
    }

    // A remote call is one trace: the client and server gRPC activities name the operation and enclose the invoker's operation activity.
    // The server request duration is routed by the operation method.
    [Fact]
    public async Task Remote_calls_are_traced_per_operation()
    {
        await using var fixture = await TransportFixture.StartAsync();
        var activities = new System.Collections.Concurrent.ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Corfedo.Operations" or "Microsoft.AspNetCore" or "Grpc.Net.Client" or "Corfedo.Tests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        var routes = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Microsoft.AspNetCore.Hosting" && instrument.Name == "http.server.request.duration") listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            foreach (var tag in tags) if (tag.Key == "http.route") routes.Enqueue(tag.Value as string);
        });
        meters.Start();
        using var source = new ActivitySource("Corfedo.Tests");
        ActivityTraceId trace;
        using (var parent = source.StartActivity("remote-call"))
        {
            trace = parent!.TraceId;
            await fixture.Remote.InvokeAsync(new EchoRequest { Value = "hello", RequestId = Guid.NewGuid() }, fixture.Authority, Ct);
        }
        await Eventual.UntilAsync(() => Task.FromResult(activities.Count(x => x.TraceId == trace) >= 4), "trace completion");
        var traced = activities.Where(x => x.TraceId == trace).ToArray();
        const string method = "/corfedo.operations.Operations/test.echo";
        Assert.Contains(traced, x => x.Source.Name == "Grpc.Net.Client" && Equals(x.GetTagItem("grpc.method"), method));
        Assert.Contains(traced, x => x.Source.Name == "Microsoft.AspNetCore" && Equals(x.GetTagItem("grpc.method"), method));
        await Eventual.UntilAsync(() => Task.FromResult(routes.Contains(method)), "routed request duration");
        var operation = Assert.Single(traced, x => x.Source.Name == "Corfedo.Operations");
        Assert.Equal("test.echo", operation.OperationName);
        Assert.Equal("remote", operation.GetTagItem("transport"));
        Assert.Equal("ok", operation.GetTagItem("outcome"));
    }

    private static NestedValue Nested(int depth) => depth == 0 ? new() : new() { Inner = Nested(depth - 1) };

    private static byte[] Bytes(MessagePackWriterAction write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        write(ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private delegate void MessagePackWriterAction(ref MessagePackWriter writer);

    private static byte[] Payload(InvocationAuthority authority, MessagePackWriterAction payload) => Bytes((ref MessagePackWriter w) =>
    {
        w.WriteArrayHeader(2);
        MessagePackSerializer.Serialize(ref w, authority, WireSerializer.Options);
        payload(ref w);
    });

    private static readonly Marshaller<byte[]> Identity = Marshallers.Create(value => value, value => value);

    // Sends raw bytes to an operation method over a channel without client message limits.
    private static async Task<byte[]> Raw(TransportFixture fixture, string method, byte[] payload, string? schema = "")
    {
        var handler = new SocketsHttpHandler();
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { fixture.Client.Certificate };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, errors) => errors == SslPolicyErrors.None || errors == SslPolicyErrors.RemoteCertificateChainErrors;
        using var channel = GrpcChannel.ForAddress(fixture.Address, new() { HttpHandler = handler, MaxSendMessageSize = null, MaxReceiveMessageSize = null });
        var headers = new Metadata { { OperationMethods.WorkloadHeader, WorkloadTokens.Create(fixture.Client, fixture.Role, PlatformRole.Gateway, DateTimeOffset.UtcNow) } };
        if (schema is not null) headers.Add(OperationMethods.SchemaHeader, schema.Length == 0 ? fixture.Methods.SchemaHash : schema);
        return await channel.CreateCallInvoker().AsyncUnaryCall(new Method<byte[], byte[]>(MethodType.Unary, OperationMethod.Service, method, Identity, Identity),
            null, new(headers, cancellationToken: Ct), payload);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
