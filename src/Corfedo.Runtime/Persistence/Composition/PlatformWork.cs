using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Persistence.Composition;

/// <summary>
/// The application's services and configuration for Corfedo Work registrations: <see cref="DurableWork"/> registers the store, areas register
/// their lease sources and jobs with the policies their settings define, and every contribution's host settings (<see cref="Configure"/>)
/// apply to the one Corfedo Work host the application adds after all contributions. A definition registered only for requesting
/// (<c>AddJobDefinition</c>) applies only when no contribution runs its jobs in the same process, since Corfedo Work registers a key once.
/// Likewise a process's signals come from its store when it composes one (<see cref="HasStore"/>), and from <see cref="DurableWorkSignals"/>
/// alone otherwise, since Corfedo Work refuses both in one process.
/// </summary>
public sealed record PlatformWork
{
    private readonly List<Action<WorkBuilder>> _host = [];
    private readonly HashSet<string> _run = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action> _requestOnly = new(StringComparer.Ordinal);

    public required IServiceCollection Services { get; init; }
    public required IConfiguration Configuration { get; init; }

    /// <summary>
    /// Whether this process composes <see cref="DurableWork"/>. Every component that registers work requires it, so a process without it
    /// contributes only <see cref="DurableWorkSignals"/> and gets no Corfedo Work host.
    /// </summary>
    public required bool HasStore { get; init; }

    /// <summary>The application's generated subscription list, which processes that publish events require (<see cref="AddEvents"/>).</summary>
    public EventSubscriptions? Events { get; init; }

    /// <summary>Adds settings of the process's Corfedo Work host, such as its shutdown grace or the framework's retention job.</summary>
    public void Configure(Action<WorkBuilder> configure) => _host.Add(configure);

    /// <summary>Records that this process runs the jobs of definition <paramref name="key"/>.</summary>
    internal void Runs(string key) => _run.Add(key);

    /// <summary>Adds <paramref name="register"/> for definition <paramref name="key"/> at <see cref="AddHost"/> unless a contribution runs its jobs.</summary>
    internal void RequestsOnly(string key, Action register) => _requestOnly.TryAdd(key, register);

    /// <summary>
    /// Registers the publish of events (<see cref="PlatformEvents"/>) over the subscription list, and every subscription definition for
    /// requesting, so a publisher requests the jobs of subscribers that other processes run. A process without the list cannot publish.
    /// </summary>
    internal void AddEvents()
    {
        var events = Events ?? throw new InvalidOperationException("This process publishes events, but the application supplied no subscription list.");
        Services.AddSingleton(events).AddSingleton<PlatformEvents>();
        foreach (var subscription in events.All)
            RequestsOnly(subscription.Definition.Key, () => subscription.Register(Services));
    }

    /// <summary>
    /// Adds the request-only definitions no contribution runs and the Corfedo Work host with every contribution's settings when the process
    /// composes the store, and refuses jobs, definitions or host settings without it; called once, after all contributions.
    /// </summary>
    public void AddHost()
    {
        if (!HasStore)
        {
            if (_host.Count > 0 || _run.Count > 0 || _requestOnly.Count > 0)
                throw new InvalidOperationException("This process registers Corfedo Work jobs or host settings but composes no store: require DurableWork.");
            return;
        }

        foreach (var (key, register) in _requestOnly)
            if (!_run.Contains(key))
                register();
        Services.AddWork(builder =>
        {
            // Every process that stores a definition records its attempts in the run history, so all of them store the same revision.
            builder.ConfigureJson(PlatformJobs.StrictJson).RunHistory();
            foreach (var configure in _host) configure(builder);
        });
    }
}
