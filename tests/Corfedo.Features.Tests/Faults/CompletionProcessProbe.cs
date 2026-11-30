using Corfedo.Features.Indexing.Recovery;
using Corfedo.Testing.Processes;
using System.Text.Json;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Work;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Completion;

namespace Corfedo.Features.Tests.Faults;

internal sealed record CompletionProcessInput
{
    public required string Mode { get; init; }
    public required string BarrierDirectory { get; init; }
    public required EngineArtifactSettings Storage { get; init; }
    public EngineIndexingOptions Indexing { get; init; } = new();
}

/// <summary>The validation lease a probe held, as its parent compares owners and epochs.</summary>
internal sealed record ProbeLease(Guid Owner, long Epoch)
{
    public static string Serialize(Lease<AttemptKey> lease) => JsonSerializer.Serialize(new ProbeLease(lease.Owner.Value, lease.Epoch));
}

internal static class CompletionProcessProbe
{
    public static async Task<int> RunAsync()
    {
        var connection = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_POSTGRES")
            ?? throw new InvalidOperationException("Missing completion-probe connection.");
        var input = JsonSerializer.Deserialize<CompletionProcessInput>(await Console.In.ReadToEndAsync())!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        var ct = deadline.Token;
        var storage = input.Storage.Create();
        await using var control = await ControlProcess.StartAsync(connection, input.Storage,
            interceptors: input.Mode == "crash-before-final-commit" ? [new ExitBeforeFinalCommit()] : null, configuration: ProfileHost.Values(input.Indexing));
        var host = control.Host;
        try
        {
            var destination = host.Services.GetRequiredService<OperationInvoker>();
            var leases = host.Services.GetRequiredService<LeaseOperations>();
            var claimed = Assert.Single(await leases.ClaimDueAsync(new CompletionValidationSource(input.Indexing).Source, 1, ct));
            var tenant = Guid.ParseExact(claimed.Partition!, "D");
            if (input.Mode is not ("stale-owner" or "database-loss"))
            {
                await new CompletionValidationHandler(destination, storage).ProcessAsync(claimed.Lease, tenant, ct);
                await File.WriteAllTextAsync(Path.Combine(input.BarrierDirectory, "recovered"), ProbeLease.Serialize(claimed.Lease), ct);
                return 0;
            }
            var received = (await destination.InvokeSystemAsync(new BeginEngineCompletion { TenantId = tenant, Lease = claimed.Lease }, ct))!;
            var attempt = received.Attempt;
            var claim = new CompletionClaim { TenantId = tenant, RepositoryId = attempt.RepositoryId, Lease = claimed.Lease };
            var content = new ContentIdentity { TenantId = EngineGuid.ToBytes(claim.TenantId), RepositoryId = checked((ulong)claim.RepositoryId),
                Build = new() { BuildId = EngineGuid.ToBytes(claim.BuildId), Attempt = checked((uint)claim.AttemptNumber) }, SourceRevision = received.Build.PinnedCommit };
            var artifacts = await storage.ValidateAsync(ArtifactReference.Parser.ParseFrom(attempt.CompletionPayload!), content,
                attempt.OutputBackend, attempt.OutputKeyPrefix, received.Build.CapturedSettings.DependenciesEnabled,
                ct, attempt.MaximumOutputBytes);
            await File.WriteAllTextAsync(Path.Combine(input.BarrierDirectory, "validated"), ProbeLease.Serialize(claim.Lease), ct);
            if (input.Mode == "database-loss")
            {
                await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(input.BarrierDirectory, "disconnected"))),
                    "cut this Control process's PostgreSQL sockets", TimeSpan.FromSeconds(20));
                await Assert.ThrowsAnyAsync<Exception>(() => leases.RenewAsync(claim.Lease, ct).AsTask());
                var finalFailure = await Assert.ThrowsAsync<Corfedo.Contracts.Execution.OperationFailure>(() => destination.InvokeSystemAsync(new FinalizeEngineCompletion {
                    Claim = claim, Result = CompletionProcessingResult.Accepted, Artifacts = artifacts }, ct).AsTask());
                Assert.Equal(Corfedo.Contracts.Execution.FailureCode.Unavailable, finalFailure.Code);
                await File.WriteAllTextAsync(Path.Combine(input.BarrierDirectory, "database-loss-observed"), "renew/finalize refused", ct);
            }
            await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(input.BarrierDirectory, "resume"))),
                "resume stale Control after takeover", TimeSpan.FromSeconds(70));
            Assert.False((await leases.RenewAsync(claim.Lease, ct)).Valid);
            foreach (var result in new[] { CompletionProcessingResult.Accepted, CompletionProcessingResult.Rejected,
                CompletionProcessingResult.Retry, CompletionProcessingResult.IndexerFailure })
                Assert.False(await destination.InvokeSystemAsync(new FinalizeEngineCompletion { Claim = claim,
                    Result = result, Artifacts = artifacts, ErrorCode = "STALE_TEST_OWNER" }, ct));
            return 0;
        }
        finally { await control.DisposeAsync(); }
    }

    private sealed class ExitBeforeFinalCommit : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<IndexBuildAttempt>().Any(x => x.Entity.State == IndexAttemptState.Accepted) == true)
                Environment.Exit(74);
            return ValueTask.FromResult(result);
        }
    }
}
