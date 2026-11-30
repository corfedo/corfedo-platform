using System.Globalization;
using Corfedo.Work;

namespace Corfedo.Data.Entities.Indexing;

/// <summary>The key of a build attempt: its build and its number within the build.</summary>
public readonly record struct AttemptKey
{
    public required Guid BuildId { get; init; }
    public required int AttemptNumber { get; init; }
    public override string ToString() => CompletionValidationLeases.Codec.Format(this);
}

/// <summary>
/// The Corfedo Work lease source of received engine completions: an attempt is due from the transaction that receives its completion, and a
/// Control process holds it while it validates the completion's artifacts. Its fields carry the <c>Validation</c> prefix, since the attempt's
/// own <c>LeaseExpiresAt</c> is the indexer's build lease; the partition is the tenant. <see cref="Source"/> is the definition the model maps and
/// that schedules use; Control claims with its own policy (<see cref="Define"/>), which changes no column.
/// </summary>
public static class CompletionValidationLeases
{
    public const string Name = "indexing.completion-validation";

    public static readonly LeaseFields Fields = new()
    {
        DueAt = "ValidationDueAt", LeaseOwner = "ValidationOwner", LeaseEpoch = "ValidationEpoch", LeaseExpiresAt = "ValidationLeaseExpiresAt",
        Takeovers = "ValidationTakeovers", Failures = "ValidationFailures", SettledEpoch = "ValidationSettledEpoch",
        LeaseOutstanding = "ValidationLeaseOutstanding", SettleFailures = "ValidationSettleFailures", SettleRetryAt = "ValidationSettleRetryAt",
        CancelRequestedAt = "ValidationCancelRequestedAt", ExecutionId = "ValidationExecutionId", EndedCompletionId = "ValidationEndedCompletionId",
        EndedDigest = "ValidationEndedDigest"
    };

    public static readonly IKeyCodec<AttemptKey> Codec = new AttemptKeyCodec();

    public static readonly LeaseSource<AttemptKey> Source = Define(new() { Duration = TimeSpan.FromSeconds(30) });

    public static LeaseSource<AttemptKey> Define(LeasePolicy policy) =>
        LeaseSource.Define(Name, StoreLocation.Table("indexing", "build_attempts"), Codec, policy, nameof(IndexBuildAttempt.TenantId), Fields);

    private sealed class AttemptKeyCodec : IKeyCodec<AttemptKey>
    {
        public IReadOnlyList<KeyField> Fields { get; } =
            [new(nameof(IndexBuildAttempt.BuildId), KeyFieldType.Guid), new(nameof(IndexBuildAttempt.AttemptNumber), KeyFieldType.Int32)];

        public void Write(AttemptKey key, IKeyWriter writer)
        {
            writer.Write(key.BuildId);
            writer.Write(key.AttemptNumber);
        }

        public AttemptKey Read(IKeyReader reader) => new() { BuildId = reader.ReadGuid(), AttemptNumber = reader.ReadInt32() };

        public string Format(AttemptKey key) => key.BuildId.ToString("D") + "/" + key.AttemptNumber.ToString(CultureInfo.InvariantCulture);

        public AttemptKey Parse(string value)
        {
            var slash = value.IndexOf('/', StringComparison.Ordinal);
            if (slash < 0) throw new FormatException("An attempt key is a build ID and an attempt number.");
            return new()
            {
                BuildId = Guid.ParseExact(value.AsSpan(0, slash), "D"),
                AttemptNumber = int.Parse(value.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture)
            };
        }
    }
}
