using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Corfedo.Host.Tests.Composition;

[Trait("Category", "Integration")]
public sealed class WorkDispatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Corfedo_work_registers_the_process_and_dispatches_once_the_host_has_started()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var blocker = new BlockedStart();
        // The blocker starts after Corfedo Work's host, so the host has not started while it waits.
        await using var host = await AccessTestHost.BuildAsync(database, TestOperations.Gateway, profile: AccessTestHost.Combined,
            overrides: builder => builder.Services.AddSingleton<IHostedService>(blocker));
        var start = host.StartAsync(Ct);
        await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(0, await ProcessesAsync(database));
        blocker.Release.SetResult();
        await start;
        await Eventual.UntilAsync(async () => await ProcessesAsync(database) == 1, "the process registration after the start");
    }

    private static async Task<long> ProcessesAsync(PostgresDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM work.processes WHERE stopped_at IS NULL", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed class BlockedStart : IHostedService
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            Entered.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
