using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Corfedo.Work.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Corfedo.Testing.Execution;

/// <summary>
/// A Corfedo Work host over a test database for tests that run job handlers and job-requesting code directly. It registers the definitions
/// the code under test requests (<see cref="Operations"/>), hands out attempts of a holding job (<see cref="HoldAsync"/>) whose guard
/// fences the handlers' writes as a claimed job's would, and reads the jobs the code requested from Corfedo Work's table.
/// </summary>
public sealed class TestJobs : IAsyncDisposable
{
    public sealed record HoldArgs(Guid Hold);

    /// <summary>The holding job; it runs until its hold is disposed or its lease is lost.</summary>
    public static readonly JobDefinition<HoldArgs> Hold = JobDefinition.Create<HoldArgs>("test.hold", policy: new() { Attempts = 1 });

    /// <summary>The PostgreSQL application name of the host's sessions, so probes of the database can tell them from the code under test.</summary>
    public const string ApplicationName = "corfedo-test-jobs";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<Guid, (TaskCompletionSource<JobRun> Held, TaskCompletionSource Released)> _holds = new();
    private readonly NpgsqlDataSource _dataSource;
    private IHost _host = null!;

    private TestJobs(string connectionString) =>
        _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = ApplicationName }.ConnectionString);

    public JobOperations Operations { get; private set; } = null!;

    /// <summary>Starts the host over <paramref name="connectionString"/>, registering <paramref name="requested"/> for requests and cancellation.</summary>
    public static async Task<TestJobs> StartAsync(string connectionString, params JobDefinition[] requested)
    {
        var jobs = new TestJobs(connectionString);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddPostgreSqlWorkStore(jobs._dataSource, DurableWork.Schema, WorkSchemaMode.Verify);
        foreach (var definition in requested.Distinct()) AddDefinition(builder.Services, definition);
        builder.Services.AddJob(Hold, jobs.RunHoldAsync, job => job.Capacity(64).Lease(TimeSpan.FromSeconds(30)));
        builder.Services.AddWork(work => work.PollingInterval(TimeSpan.FromMilliseconds(100)).ShutdownGrace(TimeSpan.Zero));
        jobs._host = builder.Build();
        await jobs._host.StartAsync();
        jobs.Operations = jobs._host.Services.GetRequiredService<JobOperations>();
        return jobs;
    }

    /// <summary>A running attempt of the holding job, in <paramref name="tenantId"/>'s partition when given.</summary>
    public async Task<JobHold> HoldAsync(Guid? tenantId = null, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        var hold = (Held: new TaskCompletionSource<JobRun>(TaskCreationOptions.RunContinuationsAsynchronously), Released: new TaskCompletionSource());
        _holds[id] = hold;
        await Operations.RequestAsync(Hold, new HoldArgs(id),
            options: new() { Partition = tenantId is { } tenant ? PlatformJobs.Partition(tenant) : null, Mode = RequestMode.New },
            cancellationToken: cancellationToken);
        return new(this, await hold.Held.Task.WaitAsync(Wait, cancellationToken), hold.Released);
    }

    /// <summary>The outstanding jobs of <paramref name="definition"/>, scheduled or running, oldest first.</summary>
    public async Task<IReadOnlyList<TestJob>> OutstandingAsync(JobDefinition definition, CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand($"""
            SELECT id, subject_id, merge_key, partition_key, due_at, lease_expires_at IS NOT NULL, args, pending_args IS NOT NULL
            FROM {DurableWork.Schema}.jobs WHERE definition = @definition AND state = 0 ORDER BY created_at, id
            """);
        command.Parameters.AddWithValue("definition", definition.Key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var jobs = new List<TestJob>();
        while (await reader.ReadAsync(cancellationToken))
            jobs.Add(new()
            {
                Id = reader.GetGuid(0), SubjectId = reader.IsDBNull(1) ? null : reader.GetString(1), MergeKey = MergeKey(reader.IsDBNull(2) ? null : reader.GetString(2)),
                Partition = reader.GetString(3), DueAt = reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4), Running = reader.GetBoolean(5),
                Args = Encoding.UTF8.GetString(reader.GetFieldValue<byte[]>(6)), FollowUp = reader.GetBoolean(7)
            });
        return jobs;
    }

    // The stored merge identity is a subject's kind and identifier, or a requested merge key behind U+0001.
    private static string? MergeKey(string? identity) => identity is ['\u0001', .. var key] ? key : null;

    /// <summary>Removes the outstanding jobs of <paramref name="definition"/> and returns how many there were.</summary>
    public async Task<int> ClearAsync(JobDefinition definition, CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand($"DELETE FROM {DurableWork.Schema}.jobs WHERE definition = @definition AND state = 0");
        command.Parameters.AddWithValue("definition", definition.Key);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Removes one outstanding job.</summary>
    public async Task ClearAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand($"DELETE FROM {DurableWork.Schema}.jobs WHERE id = @id AND state = 0");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Another holder takes over every running attempt of the holding job, so their guarded writes no longer commit.</summary>
    public async Task LoseHoldsAsync(CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand($"""
            UPDATE {DurableWork.Schema}.jobs SET lease_owner = gen_random_uuid(), lease_epoch = lease_epoch + 1,
                lease_expires_at = clock_timestamp() + interval '1 hour'
            WHERE definition = @definition AND state = 0 AND lease_owner IS NOT NULL
            """);
        command.Parameters.AddWithValue("definition", Hold.Key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var hold in _holds.Values) hold.Released.TrySetResult();
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
        await _dataSource.DisposeAsync();
    }

    // Another holder takes the job over: the hold's guard and completion fail as a superseded attempt's do.
    internal async Task TakeOverAsync(JobRun run, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand($"""
            UPDATE {DurableWork.Schema}.jobs SET lease_owner = gen_random_uuid(), lease_epoch = lease_epoch + 1,
                lease_expires_at = clock_timestamp() + interval '1 hour'
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", run.Id.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async ValueTask<JobDisposition> RunHoldAsync(HoldArgs args, JobRun run, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (!_holds.TryGetValue(args.Hold, out var hold)) return JobResult.Completed;
        hold.Held.TrySetResult(run);
        try { await hold.Released.Task.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        return JobResult.Completed;
    }

    private static void AddDefinition(IServiceCollection services, JobDefinition definition)
    {
        var args = definition.GetType();
        while (args is not null && !(args.IsGenericType && args.GetGenericTypeDefinition() == typeof(JobDefinition<>))) args = args.BaseType;
        typeof(JobServiceCollectionExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(x => x.Name == nameof(JobServiceCollectionExtensions.AddJobDefinition) && x.GetParameters().Length == 3)
            .MakeGenericMethod(args!.GetGenericArguments()[0]).Invoke(null, [services, definition, null]);
    }
}

/// <summary>An attempt of the holding job; disposing it lets the attempt complete.</summary>
public sealed class JobHold(TestJobs jobs, JobRun run, TaskCompletionSource released) : IAsyncDisposable
{
    public JobRun Run { get; } = run;

    /// <summary>Another holder takes the job over, so this attempt's guarded writes no longer commit.</summary>
    public Task LoseAsync(CancellationToken cancellationToken = default) => jobs.TakeOverAsync(Run, cancellationToken);

    public ValueTask DisposeAsync()
    {
        released.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

/// <summary>An outstanding job as Corfedo Work stores it; <see cref="Args"/> is its JSON.</summary>
public sealed record TestJob
{
    public required Guid Id { get; init; }
    public string? SubjectId { get; init; }
    /// <summary>The merge key the job was requested with; null for a job with a subject.</summary>
    public string? MergeKey { get; init; }
    public required string Partition { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public required bool Running { get; init; }
    public required string Args { get; init; }
    /// <summary>Whether a request arrived while the job ran, so it runs once more after this execution.</summary>
    public required bool FollowUp { get; init; }
}
