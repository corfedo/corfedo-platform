using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Search;
using Corfedo.Client.Transport;
using Corfedo.Runtime.Security;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.History;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Features.Tests.Search.History;

[Trait("Category", "Integration")]
public sealed class GatewayReadCompletedTests
{
    // A recorded batch held before its first SQL retains one large event; full-byte admission drops immediately, adds no SQL, and releases after one owned transaction.
    [Fact]
    public async Task Full_byte_budget_drops_without_waiting_or_database_work()
    {
        await using var f = await IdentityFixture.CreateAsync(); var gate = new BatchFault { Hold = true }; var commands = new DatabaseCommandCapture();
        var input = new SearchHistoryInput { Query = "needle", Scope = new()
        { RepositoryIds = Enumerable.Range(1, 10000).Select(x => (long)x).ToArray(), ExcludedRepositoryIds = Enumerable.Range(10001, 10000).Select(x => (long)x).ToArray() } };
        var authority = f.Authority with { Provenance = f.Authority.Provenance with { Channel = InvocationChannel.Browser } };
        var bytes = GatewayReadCompletedPublisher.EstimateBytes(authority, input); var stamp = await SearchHistoryTests.StampAsync(f, authority);
        await using var transport = await Start(f, gate, commands, bytes);
        var publisher = transport.Services.GetRequiredService<GatewayReadCompletedPublisher>();
        var observed = new System.Collections.Concurrent.ConcurrentBag<long>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) => { if (instrument.Name == "corfedo.gateway.read_completed.reserved_bytes") listener.EnableMeasurementEvents(instrument); };
        meter.SetMeasurementEventCallback<long>((_, value, _, _) => observed.Add(value)); meter.Start();
        try
        {
            Publish(transport, authority, stamp, input); await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            ((long[])input.Scope.RepositoryIds!)[0] = 999999;
            Assert.Equal(bytes, publisher.ReservedBytes); meter.RecordObservableInstruments(); Assert.Contains(bytes, observed);
            var count = commands.Commands.Count; var watch = Stopwatch.StartNew(); Publish(transport, authority, stamp, input);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1)); Assert.Equal(1, publisher.DroppedEvents);
            Assert.Equal(count, commands.Commands.Count); Assert.Equal(bytes, publisher.ReservedBytes);
        }
        finally { gate.Release.TrySetResult(); }
        await Drained(publisher); Assert.Equal(0, publisher.FailedBatches);
        Assert.Equal(1, commands.TransactionStarts); Assert.Equal(1, commands.TransactionCommits);
        await using var db = f.TenantDb(); Assert.Equal(1L, (await db.SearchHistoryEntries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Scope.RepositoryIds![0]);
    }

    // Three controlled database failures are swallowed by the batch handler, leave no entries or retained bytes, and do not prevent a later eligible event from recording.
    [Fact]
    public async Task Failing_batches_release_admission_and_later_records_succeed()
    {
        await using var f = await IdentityFixture.CreateAsync(); var fault = new BatchFault { FailWrites = true }; var commands = new DatabaseCommandCapture();
        await using var transport = await Start(f, fault, commands);
        var publisher = transport.Services.GetRequiredService<GatewayReadCompletedPublisher>(); var stamp = await SearchHistoryTests.StampAsync(f, f.Authority);
        for (var i = 0; i < 3; i++)
        {
            Publish(transport, f.Authority with { Provenance = f.Authority.Provenance with { Channel = InvocationChannel.Browser } }, stamp, new() { Query = "failure" });
            await Drained(publisher); Assert.Equal(i + 1, publisher.FailedBatches);
        }
        Assert.Equal(3, fault.Failures); Assert.Equal(3, commands.TransactionStarts);
        await using (var db = f.TenantDb()) Assert.Empty(await db.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        fault.FailWrites = false;
        Publish(transport, f.Authority with { Provenance = f.Authority.Provenance with { Channel = InvocationChannel.Browser } }, stamp, new() { Query = "recovered" });
        await Drained(publisher); Assert.Equal(3, publisher.FailedBatches);
        await using var check = f.TenantDb(); Assert.Equal("recovered", (await check.SearchHistoryEntries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Query);
    }

    // The real batched route records only an opted-in successful browser first page; repeats refresh one entry while other channels, outcomes, previews and content reads remain absent.
    [Fact]
    public async Task Eligibility_and_deduplication_apply_after_queue_drain()
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var publisher = transport.Services.GetRequiredService<GatewayReadCompletedPublisher>(); var browser = f.Authority with { Provenance = f.Authority.Provenance with { Channel = InvocationChannel.Browser } };
        var stamp = await SearchHistoryTests.StampAsync(f, browser);
        Publish(transport, browser, stamp, new() { Query = "eligible" }); Publish(transport, browser, stamp, new() { Query = "eligible" });
        foreach (var channel in new[] { InvocationChannel.Api, InvocationChannel.Mcp })
            Publish(transport, browser with { Provenance = browser.Provenance with { Channel = channel, Origin = channel } }, stamp, new() { Query = "other-channel" });
        // A partial first page is recorded like a complete one (SearchHistoryRecordingTests); the other outcomes are not.
        foreach (var outcome in Enum.GetValues<GatewayReadCompletedOutcome>().Where(x => x is not (GatewayReadCompletedOutcome.Success or GatewayReadCompletedOutcome.Partial)))
            Publish(transport, browser, stamp, new() { Query = "failed" }, outcome: outcome);
        Publish(transport, browser, stamp, new() { Query = "" }, outcome: GatewayReadCompletedOutcome.Invalid);
        Publish(transport, browser, stamp, new() { Query = "(" }, outcome: GatewayReadCompletedOutcome.Invalid);
        Publish(transport, browser, stamp, new() { Query = "continuation" }, firstPage: false);
        Publish(transport, browser, stamp, new() { Query = "preview" }, preview: true);
        foreach (var kind in new[] { GatewayReadCompletedKind.File, GatewayReadCompletedKind.FileSymbols, GatewayReadCompletedKind.DirectoryTree, GatewayReadCompletedKind.SourceChunks })
            publisher.Publish(transport.Services.GetRequiredService<GatewayReadCompletedQueue>(), kind, browser, stamp, null, true, false,
                    SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 1, TimeSpan.Zero, GatewayRankingRoundsOutcome.None, repositoryId: 1);
        Publish(transport, browser, stamp, new() { Query = "disabled" }, history: SearchHistoryRecording.Disabled);
        Publish(transport, browser with { Provenance = browser.Provenance with { RunId = Guid.NewGuid(), ToolInvocationId = Guid.NewGuid(), Channel = InvocationChannel.Ai } }, stamp, new() { Query = "run" });
        await Drained(publisher); Assert.Equal(0, publisher.FailedBatches);
        Assert.Equal(0, publisher.DroppedEvents);
        var first = Assert.Single((await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken)).Entries);
        Assert.Equal("eligible", first.Query);
        Publish(transport, browser, stamp, new() { Query = "eligible" }); await Drained(publisher);
        var repeated = Assert.Single((await transport.RemoteCatalog.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken)).Entries);
        Assert.Equal(first.EntryId, repeated.EntryId); Assert.True(repeated.LastSubmittedAt > first.LastSubmittedAt);
    }

    // Queued history rechecks authority at write time: opt-out, membership removal or a missing tenant fence prevents recording and releases its reservation.
    [Theory]
    [InlineData("preference")] [InlineData("membership")] [InlineData("fence")]
    public async Task Queued_activity_cannot_restore_opted_out_or_removed_history(string transition)
    {
        await using var f = await IdentityFixture.CreateAsync(); var gate = new BatchFault { Hold = true };
        await using var transport = await Start(f, gate, new()); var publisher = transport.Services.GetRequiredService<GatewayReadCompletedPublisher>();
        var authority = f.Authority with { TenantId = transition == "membership" ? f.OtherTenant : f.Tenant, Provenance = f.Authority.Provenance with { Channel = InvocationChannel.Browser } };
        var stamp = await SearchHistoryTests.StampAsync(f, authority);
        try
        {
            Publish(transport, authority, stamp, new() { Query = "queued" });
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (transition == "membership")
            {
                // Deleting the membership directly stands in for removal; the recorder checks for an active membership in its transaction.
                await using var target = f.TenantDb(authority.TenantId); await target.Memberships.Where(x => x.ActorId == f.Actor).ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
            }
            else if (transition == "fence")
            {
                // Controlled missing-authority metadata must fail closed even though the membership is present.
                await using var target = f.TenantDb(); await target.TenantAccessStates.ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
            }
            else await transport.RemoteCatalog.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = false }, f.Authority, TestContext.Current.CancellationToken);
        }
        finally { gate.Release.TrySetResult(); }
        await Drained(publisher); Assert.Equal(0, publisher.FailedBatches);
        await using var check = f.TenantDb(authority.TenantId); Assert.Empty(await check.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // A search event carries the input of its history and how its module ranking rounds ended; other reads carry neither.
    [Fact]
    public void Search_events_carry_history_input_and_other_reads_none()
    {
        var authority = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser } };
        var input = new SearchHistoryInput { Query = "needle" };
        using var publisher = new GatewayReadCompletedPublisher(new(), NullLogger<GatewayReadCompletedPublisher>.Instance);
        var queue = new GatewayReadCompletedQueue();
        publisher.Publish(queue, GatewayReadCompletedKind.Search, authority, null, input, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        Assert.Equal(0, publisher.DroppedEvents);
        publisher.Publish(queue, GatewayReadCompletedKind.Search, authority, null, null, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        Assert.Equal(1, publisher.DroppedEvents);
        publisher.Publish(queue, GatewayReadCompletedKind.Usages, authority, null, input, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        Assert.Equal(2, publisher.DroppedEvents);
        publisher.Publish(queue, GatewayReadCompletedKind.Usages, authority, null, null, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        Assert.Equal(2, publisher.DroppedEvents);
        publisher.Publish(queue, GatewayReadCompletedKind.Search, authority, null, input, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Failed, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.Unfinished);
        Assert.Equal(2, publisher.DroppedEvents);
        publisher.Publish(queue, GatewayReadCompletedKind.Usages, authority, null, null, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.Ranked);
        Assert.Equal(3, publisher.DroppedEvents);
    }

    // A queue that no longer accepts events releases the reservation at once; concurrent publications into a queue nobody records stay within
    // the byte budget and drop the rest.
    [Fact]
    public async Task Publisher_failure_releases_its_reservation_and_concurrent_admission_stays_in_budget()
    {
        var authority = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser } };
        var input = new SearchHistoryInput { Query = "needle" }; var bytes = GatewayReadCompletedPublisher.EstimateBytes(authority, input);
        using var publisher = new GatewayReadCompletedPublisher(new() { MaximumRetainedBytes = bytes * 2 }, NullLogger<GatewayReadCompletedPublisher>.Instance);
        var closed = new GatewayReadCompletedQueue(); closed.Complete();
        publisher.Publish(closed, GatewayReadCompletedKind.Search, authority, null, input, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        Assert.Equal(0, publisher.ReservedBytes); Assert.Equal(1, publisher.DroppedEvents);
        var queue = new GatewayReadCompletedQueue();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            publisher.Publish(queue, GatewayReadCompletedKind.Search, authority, null, input, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None))));
        Assert.Equal(bytes * 2, publisher.ReservedBytes); Assert.Equal(7, publisher.DroppedEvents);
        var queued = 0; while (queue.Reader.TryRead(out _)) queued++; Assert.Equal(2, queued);
    }

    // Drop metrics distinguish invalid input, exhausted admission and failed publication with fixed reason tags; a failed publication releases its bytes.
    [Fact]
    public void Drop_metrics_report_only_bounded_reasons()
    {
        var authority = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser } };
        var input = new SearchHistoryInput { Query = "needle" };
        using var publisher = new GatewayReadCompletedPublisher(new() { MaximumRetainedBytes = GatewayReadCompletedPublisher.EstimateBytes(authority, input) },
            NullLogger<GatewayReadCompletedPublisher>.Instance);
        var measurements = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        { if (instrument.Name == "corfedo.gateway.read_completed.dropped") listener.EnableMeasurementEvents(instrument); };
        meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Assert.Equal(1, tags.Length); Assert.Equal("reason", tags[0].Key);
            measurements.AddOrUpdate((string)tags[0].Value!, value, (_, current) => current + value);
        });
        meter.Start();
        var closed = new GatewayReadCompletedQueue(); closed.Complete(); var queue = new GatewayReadCompletedQueue();
        publisher.Publish(closed, GatewayReadCompletedKind.Search, authority, null, input, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        Assert.Equal(0, publisher.ReservedBytes);
        publisher.Publish(queue, GatewayReadCompletedKind.Search, authority, null, input, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        publisher.Publish(queue, GatewayReadCompletedKind.Search, authority, null, input, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Success, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        publisher.Publish(queue, GatewayReadCompletedKind.Search, authority, null, input with { Query = new string('x', 16385) }, true, false, SearchHistoryRecording.Disabled, GatewayReadCompletedOutcome.Invalid, 0, TimeSpan.Zero, GatewayRankingRoundsOutcome.None);
        Assert.Equal(3, publisher.DroppedEvents); Assert.Equal(3, measurements.Count);
        foreach (var reason in new[] { "budget", "invalid", "publish_failed" }) Assert.Equal(1, measurements[reason]);
    }

    // Recording is absent from both callable Gateway contracts; trusted system dispatch is required even for the internal batch operation.
    [Fact]
    public async Task Record_is_not_a_caller_operation()
    {
        Assert.DoesNotContain(Corfedo.Generated.Operations.Methods().Methods, x => x.Request == typeof(RecordGatewayReadCompleted));
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Destination.InvokeAsync(new RecordGatewayReadCompleted { Events = [] }, new TrustedInvocation(transport.Sender, f.Authority), TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, error.Code);
    }

    // Read provenance survives the production wire mapper; a workload without delegation rights cannot assert browser provenance, and byte configuration remains bounded.
    [Fact]
    public async Task Activity_provenance_requires_trusted_delegation_and_valid_configuration()
    {
        var authority = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = Guid.NewGuid() } };
        var wire = MessagePackSerializer.Deserialize<InvocationAuthority>(MessagePackSerializer.Serialize(authority, WireSerializer.Options, TestContext.Current.CancellationToken), WireSerializer.Options, TestContext.Current.CancellationToken);
        Assert.Equal(authority, wire);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Corfedo.Testing.Execution.InvocationAdmission.AdmitAsync(
            Corfedo.Generated.Operations.Create(), new(new InvocationCaller(PlatformRole.Worker, AssertionKind.None, ChannelSet.None) { Remote = true }, authority)))).Code);
        Assert.Throws<OperationFailure>(() => (authority with { Provenance = authority.Provenance with { Channel = (InvocationChannel)99 } }).Validate());
        Assert.Throws<InvalidOperationException>(() => new GatewayReadCompletedOptions { MaximumRetainedBytes = 4095 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new GatewayReadCompletedOptions { MaximumRetainedBytes = 1024L * 1024 * 1024 + 1 }.Validate());
        Assert.Equal(16L * 1024 * 1024, new GatewayReadCompletedOptions().MaximumRetainedBytes);
    }

    private static void Publish(AccessTransport transport, InvocationAuthority authority, AccessStamp access, SearchHistoryInput input,
        bool firstPage = true, bool preview = false, SearchHistoryRecording history = SearchHistoryRecording.ExplicitSubmission,
        GatewayReadCompletedOutcome outcome = GatewayReadCompletedOutcome.Success, GatewayReadCompletedKind kind = GatewayReadCompletedKind.Search)
    {
        transport.Services.GetRequiredService<GatewayReadCompletedPublisher>().Publish(transport.Services.GetRequiredService<GatewayReadCompletedQueue>(),
            kind, authority, access, input, firstPage, preview, history, outcome, 1, TimeSpan.FromMilliseconds(1), GatewayRankingRoundsOutcome.None);
    }
    private static Task Drained(GatewayReadCompletedPublisher publisher) => Eventual.UntilAsync(() => Task.FromResult(publisher.ReservedBytes == 0), "activity reservation release");
    private static async Task<AccessTransport> Start(IdentityFixture f, BatchFault fault, DatabaseCommandCapture commands, long bytes = 16L * 1024 * 1024)
    {
        var connection = await f.Database.CreateRuntimeConnectionAsync();
        var transport = await AccessTransport.StartAsync(f, TestOperations.Register, connectionOverride: connection,
            configuration: new Dictionary<string, string?> { ["Search:ReadEvents:MaximumRetainedBytes"] = bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            overrides: builder => builder.InterceptProductDatabase(fault, commands));
        // The Gateway's startup work, such as the Slack deployment apps' row sync, runs its own transactions before the batches the tests count.
        commands.Reset();
        return transport;
    }
    private sealed class BatchFault : DbCommandInterceptor
    {
        public bool Hold { get; set; }
        public bool FailWrites { get; set; }
        public int Failures { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Hold && command.CommandText.Contains("FOR SHARE", StringComparison.Ordinal))
            { Entered.TrySetResult(); await Release.Task.WaitAsync(cancellationToken); }
            if (FailWrites && command.CommandText.Contains("INSERT INTO catalog.search_history", StringComparison.Ordinal))
            { Failures++; throw new InvalidOperationException("Controlled history batch failure."); }
            return result;
        }
    }
}
