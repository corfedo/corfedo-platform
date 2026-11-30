using System.Collections.Concurrent;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;

namespace Corfedo.Runtime.Tests.Snapshots;

internal sealed record TestValue(string Key, int Version, string? Group, long Bytes);

/// <summary>
/// A source over an in-memory "database" of versioned keys. A <c>ClientConnection</c> row with a key changes that key, a
/// <c>GroupAccess</c> row changes a group, and <c>ConnectionConfiguration</c> changes everything. With
/// <see cref="ObserveSessions"/>, a <c>SessionSecurity</c> row with a key is observed by that key. Loads can be held until the
/// test releases them.
/// </summary>
internal sealed class TestSource : ISnapshotSource<string, TestValue>
{
    private readonly ConcurrentDictionary<string, (int Version, string? Group)> _rows = new();
    public ConcurrentQueue<Call> Calls { get; } = new();
    public bool Hold { get; set; }
    public long ValueBytes { get; set; } = 1000;
    public Func<string, TestValue, IReadOnlyList<ChangeFeedRow>, SnapshotRefresh<TestValue>?>? Refresh { get; set; }
    public Exception? Failure { get; set; }
    public bool ObserveSessions { get; set; }
    public static string Name => "test";
    public static IReadOnlySet<ChangeKind> Kinds { get; } =
        new HashSet<ChangeKind> { ChangeKind.ClientConnection, ChangeKind.GroupAccess, ChangeKind.ConnectionConfiguration, ChangeKind.SessionSecurity };

    public void Put(string key, int version, string? group = null) => _rows[key] = (version, group);
    public void Delete(string key) => _rows.TryRemove(key, out _);
    public int Version(string key) => _rows.TryGetValue(key, out var row) ? row.Version : -1;

    public async Task<TestValue?> LoadAsync(string key, long maximumBytes, CancellationToken cancellationToken)
    {
        // The row is read first, as a transaction reads its snapshot, and returned when the test releases the load.
        var value = _rows.TryGetValue(key, out var row) ? new TestValue(key, row.Version, row.Group, ValueBytes) : null;
        var call = new Call(key, null);
        Calls.Enqueue(call);
        if (Hold) await call.Release.Task.WaitAsync(cancellationToken);
        if (Failure is { } failure) throw failure;
        return value;
    }

    public async Task<SnapshotRefresh<TestValue>?> RefreshAsync(string key, TestValue current, IReadOnlyList<ChangeFeedRow> rows, CancellationToken cancellationToken)
    {
        if (Refresh is not { } refresh) return null;
        var call = new Call(key, rows);
        Calls.Enqueue(call);
        if (Hold) await call.Release.Task.WaitAsync(cancellationToken);
        return refresh(key, current, rows);
    }

    public long Size(TestValue value) => value.Bytes;

    public void Tags(string key, TestValue value, ICollection<SnapshotTag> tags)
    {
        tags.Add(new(ChangeKind.ClientConnection, null, key));
        if (value.Group is { } group) tags.Add(new(ChangeKind.GroupAccess, null, group));
        if (ObserveSessions) tags.Add(SnapshotTag.Observe(ChangeKind.SessionSecurity, null, key));
    }

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.ConnectionConfiguration) tags.Add(SnapshotTag.All);
        else if (row.Kind is ChangeKind.ClientConnection or ChangeKind.GroupAccess) tags.Add(new(row.Kind, null, row.Key));
        else if (row.Kind == ChangeKind.SessionSecurity) tags.Add(SnapshotTag.Observe(row.Kind, null, row.Key));
    }

    public bool MayAffectLoading(string key, ChangeFeedRow row) => row.Kind == ChangeKind.GroupAccess || row.Key == key;

    public async Task<Call> NextAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            if (Calls.TryDequeue(out var call)) return call;
            await Task.Delay(1, timeout.Token);
        }
    }

    public sealed record Call(string Key, IReadOnlyList<ChangeFeedRow>? Rows)
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
