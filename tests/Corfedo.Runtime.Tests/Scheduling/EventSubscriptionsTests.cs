using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Work;

namespace Corfedo.Runtime.Tests.Scheduling;

/// <summary>Subscription definitions, their event codec and the subscription list.</summary>
[Trait("Category", "Unit")]
public sealed class EventSubscriptionsTests
{
    [Message("test.pinged")]
    public sealed record Pinged : IEvent
    {
        public required Guid TenantId { get; init; }
        public required string Name { get; init; }
        public string? Note { get; init; }
    }

    public sealed record Unnamed : IEvent
    {
        public Guid TenantId { get; init; }
    }

    private static readonly Guid Tenant = Guid.Parse("5b0e7d3c-1f1a-4d8e-9b8a-3c2f1e0d9a7b");

    [Fact]
    public void A_subscription_is_keyed_by_its_area_and_topic_and_keeps_failed_jobs_until_handled()
    {
        var definition = EventSubscriptions.Define<Pinged>("fleet");
        Assert.Equal("events.fleet.test.pinged", definition.Key);
        var policy = definition.Policy;
        Assert.Equal((5, Timeout.InfiniteTimeSpan, TimeSpan.FromDays(1), true, TimeSpan.FromDays(30)),
            (policy.Attempts, policy.FailedRetention, policy.Retention, policy.RunHistory, policy.RunHistoryRetention));
        Assert.Equal((TimeSpan.FromMinutes(1), true, 2L), (policy.Timeout, policy.RetryTimeouts, definition.Revision));
        var custom = EventSubscriptions.Define<Pinged>("fleet", new() { Attempts = 2, Timeout = TimeSpan.FromSeconds(5) });
        Assert.Equal((2, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan), (custom.Policy.Attempts, custom.Policy.Timeout, custom.Policy.FailedRetention));
    }

    [Fact]
    public void The_factory_sets_every_retention_and_requires_a_timeout_and_a_message_name()
    {
        Assert.Throws<ArgumentException>(() => EventSubscriptions.Define<Pinged>("fleet", new() { Retention = TimeSpan.FromDays(7) }));
        Assert.Throws<ArgumentException>(() => EventSubscriptions.Define<Pinged>("fleet", new() { FailedRetention = TimeSpan.FromDays(7) }));
        Assert.Throws<ArgumentException>(() => EventSubscriptions.Define<Pinged>("fleet", new() { RunHistory = false }));
        Assert.Throws<ArgumentException>(() => EventSubscriptions.Define<Pinged>("fleet", new() { RunHistoryRetention = TimeSpan.FromDays(1) }));
        Assert.Throws<InvalidOperationException>(() => EventSubscriptions.Define<Unnamed>("fleet"));
        Assert.Throws<ArgumentException>(() => EventSubscriptions.Define<Pinged>("fleet", new() { Attempts = 2 }));
    }

    // An older subscriber reads an event with an added property; a missing nullable property reads as null; a missing required property and a
    // null in a non-nullable one fail the read.
    [Fact]
    public void The_codec_skips_unknown_properties_and_respects_required_and_nullable_ones()
    {
        var codec = EventCodec.For<Pinged>();
        var pinged = new Pinged { TenantId = Tenant, Name = "a", Note = "b" };
        Assert.Equal(pinged, codec.Read(codec.Write(pinged), codec.Version));
        Assert.Equal(pinged with { Note = null }, Read(codec, $$$"""{"TenantId":"{{{Tenant}}}","Name":"a","Added":{"Nested":1}}"""));
        Assert.Throws<JsonException>(() => Read(codec, $$"""{"TenantId":"{{Tenant}}","Note":"b"}"""));
        Assert.Throws<JsonException>(() => Read(codec, $$"""{"TenantId":"{{Tenant}}","Name":null}"""));
    }

    [Fact]
    public void The_list_refuses_a_definition_under_another_key_or_with_limited_failed_retention_and_a_key_listed_twice()
    {
        var definition = EventSubscriptions.Define<Pinged>("fleet");
        Assert.Throws<InvalidOperationException>(() => EventSubscription.Of(definition, "events.indexing.test.pinged"));
        var limited = JobDefinition.Create(definition.Key, 1, EventCodec.For<Pinged>(), new() { FailedRetention = TimeSpan.FromDays(1) });
        Assert.Throws<InvalidOperationException>(() => EventSubscription.Of(limited, definition.Key));
        var entry = EventSubscription.Of(definition, definition.Key);
        Assert.Throws<InvalidOperationException>(() => new EventSubscriptions([entry, EventSubscription.Of(EventSubscriptions.Define<Pinged>("fleet"), definition.Key)]));

        var other = EventSubscriptions.Define<Pinged>("indexing");
        var list = new EventSubscriptions([entry, EventSubscription.Of(other, other.Key)]);
        Assert.Equal([definition, other], list.For<Pinged>());
        Assert.Empty(list.For<Unnamed>());
        Assert.Same(other, list.Find(other.Key));
        Assert.Null(list.Find("events.search.test.pinged"));
    }

    private sealed class PingedHandler : IEventHandler<Pinged>
    {
        public ValueTask HandleAsync(Pinged message, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    // A subscription runs only as the list's own instance, so no process runs one that publishers do not request.
    [Fact]
    public void A_process_runs_only_listed_subscriptions()
    {
        var listed = EventSubscriptions.Define<Pinged>("fleet");
        Work(listed).AddSubscription<Pinged, PingedHandler>(listed);
        Assert.Throws<InvalidOperationException>(() => Work(listed).AddSubscription<Pinged, PingedHandler>(EventSubscriptions.Define<Pinged>("fleet")));
        Assert.Throws<InvalidOperationException>(() => Work(listed).AddSubscription<Pinged, PingedHandler>(EventSubscriptions.Define<Pinged>("indexing")));

        static PlatformWork Work(JobDefinition<Pinged> listed) => new()
        {
            Services = new ServiceCollection(), Configuration = new ConfigurationBuilder().Build(), HasStore = true,
            Events = new EventSubscriptions([EventSubscription.Of(listed, listed.Key)])
        };
    }

    private static Pinged Read(IJobArgs<Pinged> codec, string json) => codec.Read(Encoding.UTF8.GetBytes(json), codec.Version);
}
