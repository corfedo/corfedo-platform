using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Corfedo.Contracts.Execution;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Scheduling.Events;

/// <summary>
/// Marks a subscriber's static <see cref="JobDefinition{TArgs}"/> of an event as a subscription of <paramref name="area"/>, the declaring
/// area's key segment. The Host's generator collects every marked definition into the subscription list (<see cref="EventSubscriptions"/>).
/// </summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class SubscriptionAttribute(string area) : Attribute
{
    public string Area { get; } = area;
}

/// <summary>One subscription of the generated list: an event type and the subscriber's one definition of it.</summary>
public sealed record EventSubscription
{
    private EventSubscription(Type topic, JobDefinition definition, Action<IServiceCollection> register)
    {
        Topic = topic;
        Definition = definition;
        Register = register;
    }

    public Type Topic { get; }
    public JobDefinition Definition { get; }

    /// <summary>Registers the definition for requesting its jobs without running them.</summary>
    internal Action<IServiceCollection> Register { get; }

    /// <summary>
    /// The entry of <paramref name="definition"/> under the key the generator derived from its area and topic; a definition that was not
    /// created by <see cref="EventSubscriptions.Define{TEvent}"/> with that area is refused.
    /// </summary>
    public static EventSubscription Of<TEvent>(JobDefinition<TEvent> definition, string key) where TEvent : class, IEvent
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Key != key)
            throw new InvalidOperationException($"Subscription {definition.Key} is listed as {key}; declare it with the area of its attribute.");
        if (definition.Policy.FailedRetention != Timeout.InfiniteTimeSpan)
            throw new InvalidOperationException($"Subscription {key} keeps failed jobs for a limited time; create it with EventSubscriptions.Define.");
        return new(typeof(TEvent), definition, services => services.AddJobDefinition(definition));
    }
}

/// <summary>
/// The subscription list of a process: for each topic, the subscription definitions of every area the process's compilation references. The
/// Host generates it; the publish requests one job per listed subscription (<see cref="PlatformEvents"/>).
/// </summary>
public sealed class EventSubscriptions
{
    /// <summary>Key prefix of every subscription definition: <c>events.&lt;area&gt;.&lt;message name&gt;</c>.</summary>
    public const string KeyPrefix = "events.";

    /// <summary>The default timeout of one attempt of a subscription job; a subscription handler runs a few short transactions.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan CompletedRetention = TimeSpan.FromDays(1);
    private static readonly TimeSpan RunHistoryRetention = TimeSpan.FromDays(30);
    private readonly Dictionary<Type, JobDefinition[]> _topics;

    public EventSubscriptions(IEnumerable<EventSubscription> subscriptions)
    {
        All = subscriptions.ToArray();
        var duplicate = All.GroupBy(x => x.Definition.Key, StringComparer.Ordinal).FirstOrDefault(x => x.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Subscription {duplicate.Key} is listed more than once.");
        _topics = All.GroupBy(x => x.Topic).ToDictionary(x => x.Key, x => x.Select(y => y.Definition).ToArray());
    }

    public IReadOnlyList<EventSubscription> All { get; }

    /// <summary>The subscription definitions of <typeparamref name="TEvent"/>; none for a topic without subscriptions.</summary>
    public IEnumerable<JobDefinition<TEvent>> For<TEvent>() where TEvent : class, IEvent =>
        _topics.TryGetValue(typeof(TEvent), out var definitions) ? definitions.Cast<JobDefinition<TEvent>>() : [];

    /// <summary>The subscription definition with <paramref name="key"/>, or null.</summary>
    public JobDefinition? Find(string key) => All.FirstOrDefault(x => x.Definition.Key == key)?.Definition;

    /// <summary>
    /// The subscription of <paramref name="area"/> to <typeparamref name="TEvent"/>, keyed <c>events.&lt;area&gt;.&lt;message name&gt;</c>, with the
    /// event codec (<see cref="EventCodec"/>). Every process that publishes the topic stores the definition, so the policy sets every value a host
    /// default would supply: completed jobs are kept for a day, failed and timed-out ones until an operator reruns or discards them, and every
    /// attempt is recorded in the run history. <paramref name="policy"/> sets the attempts, backoff and timeout, and must set a timeout, so no
    /// handler holds its job and a slot of its process indefinitely. By default five attempts back off from a second to five minutes, and an
    /// attempt that runs longer than <see cref="DefaultTimeout"/> is cancelled and counts as a failed attempt.
    /// </summary>
    public static JobDefinition<TEvent> Define<TEvent>(string area, JobPolicy? policy = null, long revision = 2) where TEvent : class, IEvent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(area);
        policy ??= new()
        {
            Attempts = 5,
            Backoff = Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5)),
            Timeout = DefaultTimeout,
            RetryTimeouts = true
        };
        if (policy.Timeout is null)
            throw new ArgumentException("A subscription's policy sets a timeout.", nameof(policy));
        if (policy.Retention is not null || policy.FailedRetention is not null || policy.RunHistory is not null || policy.RunHistoryRetention is not null)
            throw new ArgumentException("A subscription's retention is set by its factory.", nameof(policy));
        policy = policy with
        {
            RunHistory = true,
            Retention = CompletedRetention,
            FailedRetention = Timeout.InfiniteTimeSpan,
            RunHistoryRetention = RunHistoryRetention
        };
        return JobDefinition.Create(KeyPrefix + area + "." + MessageName(typeof(TEvent)), revision, EventCodec.For<TEvent>(), policy);
    }

    private static string MessageName(Type topic) => topic.GetCustomAttribute<MessageAttribute>()?.Name
        ?? throw new InvalidOperationException($"Event type {topic.FullName} has no [Message] name.");
}

/// <summary>
/// The arguments of subscription jobs under the contract rules of events: an unknown property is skipped, so an older subscriber reads an event
/// with an added property; a missing nullable property reads as null; a missing required property or a null in a non-nullable one fails the
/// read. A change those rules do not allow takes a new argument version.
/// </summary>
public static class EventCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    public static IJobArgs<TEvent> For<TEvent>() where TEvent : class, IEvent =>
        JobArgs.Json((JsonTypeInfo<TEvent>)Options.GetTypeInfo(typeof(TEvent)));
}
