using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Google.Protobuf;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Completion;

namespace Corfedo.Features.Indexing.Recovery;

/// <summary>
/// The registration of the validation lease source (<see cref="CompletionValidationLeases"/>) with Control's policy: its lease duration, and a
/// validation that fails without recording its failure backing off as recorded failures do.
/// </summary>
public sealed class CompletionValidationSource(EngineIndexingOptions options)
{
    /// <summary>The validations one Control process runs at once, as many as artifact storage validates at once.</summary>
    public const int Capacity = 2;

    public LeaseSource<AttemptKey> Source { get; } = CompletionValidationLeases.Define(new()
    {
        Duration = options.ValidationLease, FailureBackoff = Backoff.Exponential(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60))
    });
}

/// <summary>
/// Validates a received completion while this process holds its attempt's lease; Corfedo Work claims due attempts up to
/// <see cref="CompletionValidationSource.Capacity"/>, renews the leases and takes over those whose holder was lost. The artifacts are read
/// outside any transaction; the result is recorded by <see cref="FinalizeEngineCompletion"/>, which ends the lease, or ends it and schedules
/// the next attempt after a storage failure. A validation that fails without recording a result is given back as failed and retried after the
/// failure backoff; a lost lease, a timeout or shutdown stops it, and another process takes the attempt over.
/// </summary>
public sealed class CompletionValidationHandler(OperationInvoker destination, EngineArtifactStorage storage) : ILeaseHandler<AttemptKey>
{
    public ValueTask RunAsync(LeaseRun<AttemptKey> run, CancellationToken cancellationToken) =>
        new(ProcessAsync(run.Lease, Guid.ParseExact(run.Partition!, "D"), cancellationToken));

    // The source sets no maximum takeovers: an attempt that keeps failing is ended by its recorded failures.
    public ValueTask ExhaustedAsync(LeaseRun<AttemptKey> run, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Completion validations are never exhausted by Corfedo Work.");

    /// <summary>Validates the completion of the attempt <paramref name="lease"/> holds, in <paramref name="tenant"/>.</summary>
    public async Task ProcessAsync(Lease<AttemptKey> lease, Guid tenant, CancellationToken cancellationToken)
    {
        var received = await destination.InvokeSystemAsync(new BeginEngineCompletion { TenantId = tenant, Lease = lease }, cancellationToken);
        if (received is null) return;
        var claim = new CompletionClaim { TenantId = tenant, RepositoryId = received.Attempt.RepositoryId, Lease = lease };
        FinalizeEngineCompletion result;
        try
        {
            var attempt = received.Attempt;
            if (attempt.CompletionPayloadVersion != 1) throw new ArtifactValidationException();
            if (attempt.CompletionOutcomeKind == 4)
                result = new() { Claim = claim, Result = CompletionProcessingResult.IndexerFailure };
            else
            {
                var manifest = ArtifactReference.Parser.ParseFrom(attempt.CompletionPayload!);
                var content = new ContentIdentity { TenantId = EngineGuid.ToBytes(claim.TenantId), RepositoryId = checked((ulong)claim.RepositoryId),
                    Build = new() { BuildId = EngineGuid.ToBytes(claim.BuildId), Attempt = checked((uint)claim.AttemptNumber) }, SourceRevision = received.Build.PinnedCommit };
                var artifacts = await storage.ValidateAsync(manifest, content, attempt.OutputBackend, attempt.OutputKeyPrefix,
                    received.Build.CapturedSettings.DependenciesEnabled, cancellationToken, attempt.MaximumOutputBytes);
                // Every artifact has the format the build targets, and the manifest its output revision.
                EngineArtifactFormat.Require(artifacts.Artifacts.Append(artifacts.ManifestReference).All(x => x.FormatVersion == received.Build.ArtifactFormat)
                    && artifacts.Manifest.OutputRevision == (uint)received.Build.OutputRevision);
                result = new() { Claim = claim, Result = CompletionProcessingResult.Accepted, Artifacts = artifacts };
            }
        }
        catch (MissingEngineArtifactException error) { result = new() { Claim = claim, Result = CompletionProcessingResult.Missing, ErrorCode = "ARTIFACT_MISSING", MissingArtifactHash = error.ArtifactHash }; }
        catch (Exception error) when (error is ArtifactValidationException or InvalidProtocolBufferException)
        { result = new() { Claim = claim, Result = CompletionProcessingResult.Rejected, ErrorCode = "INVALID_ARTIFACT" }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { result = new() { Claim = claim, Result = CompletionProcessingResult.Retry, ErrorCode = "STORAGE_UNAVAILABLE" }; }
        await destination.InvokeSystemAsync(result, cancellationToken);
    }
}
