using System.Data.Common;
using System.Text.Json;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Tests.Faults;

internal sealed record ReservationCrashInput
{
    public required string Claim { get; init; }
    public required ForgeProcessConfiguration Forge { get; init; }
    public required EngineArtifactSettings Storage { get; init; }
    public override string ToString() => "ReservationCrashInput { [redacted] }";
}

internal static class BuildReservationCrashProbe
{
    // This real child runs the production claim handler and exits at a named SQL boundary; secrets arrive only on stdin.
    public static async Task<int> RunAsync(string boundary)
    {
        var input = JsonSerializer.Deserialize<ReservationCrashInput>(await Console.In.ReadToEndAsync())!;
        var connection = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_POSTGRES")!;
        await using var control = await ControlProcess.StartAsync(connection, input.Storage, input.Forge,
            [new ExitAtCommit(boundary), new ExitAtAssignmentSave(boundary)]);
        await control.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(new ClaimEngineBuild { Caller = EngineControlFixture.Caller(),
            Input = ClaimBuildsRequest.Parser.ParseFrom(Convert.FromBase64String(input.Claim)) });
        return 3;
    }

    private sealed class ExitAtCommit(string boundary) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data, CancellationToken cancellationToken = default)
        {
            var state = data.Context?.ChangeTracker.Entries<IndexBuildAttempt>().SingleOrDefault()?.Entity.State;
            if (boundary == "reserved" && state == IndexAttemptState.Reserved) Environment.Exit(78);
            if (boundary == "assigned" && state == IndexAttemptState.Running) Environment.Exit(80);
            return Task.CompletedTask;
        }
    }
    private sealed class ExitAtAssignmentSave(string boundary) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken cancellationToken = default)
        {
            if (boundary == "assignment-save" && data.Context?.ChangeTracker.Entries<IndexBuildAttempt>().Any(x => x.Entity.State == IndexAttemptState.Running) == true)
                Environment.Exit(79);
            return ValueTask.FromResult(result);
        }
    }
}
