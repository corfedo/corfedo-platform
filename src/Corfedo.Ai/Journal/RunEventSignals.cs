using Corfedo.Work;

namespace Corfedo.Ai.Journal;

/// <summary>
/// Wakes the readers of this process that follow a run when its journal advances: a transaction that appends to a run's journal sends a
/// Corfedo Work signal on <see cref="Topic"/> keyed by the run, and this process's subscription wakes the run's readers. A signal carries no
/// output and may be lost, merged or spurious; readers always read the journal from PostgreSQL and also poll. When signals may have been
/// missed, as after Work's listener reconnects, every reader is woken.
/// </summary>
public sealed class RunEventSignals : ISignalSubscriber, IDisposable
{
    /// <summary>The topic of journal appends; the key is the run ID.</summary>
    public static readonly SignalTopic Topic = new("ai.run_events");

    private readonly Dictionary<Guid, HashSet<Subscription>> _runs = [];
    private readonly Lock _gate = new();
    private readonly IDisposable _subscription;

    public RunEventSignals(IWorkSignals signals) => _subscription = signals.Subscribe(Topic, this);

    void ISignalSubscriber.Received(string key)
    {
        if (Guid.TryParse(key, out var run)) Notify(run);
    }

    void ISignalSubscriber.Resync() => NotifyAll();

    public void Dispose() => _subscription.Dispose();

    public Subscription Subscribe(Guid run)
    {
        var subscription = new Subscription(this, run);
        lock (_gate)
        {
            if (!_runs.TryGetValue(run, out var readers)) _runs[run] = readers = [];
            readers.Add(subscription);
        }
        return subscription;
    }

    public void Notify(Guid run)
    {
        Subscription[] readers;
        lock (_gate) readers = _runs.TryGetValue(run, out var subscribed) ? [.. subscribed] : [];
        foreach (var reader in readers) reader.Signal();
    }

    /// <summary>Wakes every reader, after signals may have been lost.</summary>
    public void NotifyAll()
    {
        Subscription[] readers;
        lock (_gate) readers = [.. _runs.Values.SelectMany(x => x)];
        foreach (var reader in readers) reader.Signal();
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
            if (_runs.TryGetValue(subscription.Run, out var readers) && readers.Remove(subscription) && readers.Count == 0) _runs.Remove(subscription.Run);
    }

    /// <summary>One reader's wake-up: a signal since the last <see cref="Reset"/> ends the next wait at once.</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly RunEventSignals _owner;
        private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Subscription(RunEventSignals owner, Guid run) => (_owner, Run) = (owner, run);

        internal Guid Run { get; }

        /// <summary>Forgets earlier signals; the reader then reads the journal and waits only if it found nothing new.</summary>
        public void Reset()
        {
            if (Volatile.Read(ref _signal).Task.IsCompleted)
                Volatile.Write(ref _signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        /// <summary>Waits for a signal since the last reset, at most <paramref name="timeout"/>.</summary>
        public async Task WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
        {
            if (timeout <= TimeSpan.Zero) return;
            try { await Volatile.Read(ref _signal).Task.WaitAsync(timeout, time, cancellationToken); }
            catch (TimeoutException) { }
        }

        internal void Signal() => Volatile.Read(ref _signal).TrySetResult();

        public void Dispose() => _owner.Remove(this);
    }
}
