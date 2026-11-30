using Corfedo.Contracts.Execution;

namespace Corfedo.Contracts.Ai;

/// <summary>Shared validation bounds of AI API requests.</summary>
public static class AiRules
{
    public const int MaximumNameLength = 200, MaximumModelLength = 200, MaximumApiKeyLength = 4096, MaximumInstructionsLength = 4000;
    public const decimal MaximumRate = 1_000_000m, MaximumAmount = 1_000_000_000m;

    public static void Name(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameLength || name != name.Trim() || name.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, $"A name has 1–{MaximumNameLength} characters without surrounding spaces or control characters.");
    }

    public static void Model(string? model)
    {
        if (string.IsNullOrEmpty(model) || model.Length > MaximumModelLength || model.Any(c => c is <= ' ' or >= '\u007f'))
            throw new OperationFailure(FailureCode.InvalidArgument, $"A model ID has 1–{MaximumModelLength} printable ASCII characters without spaces.");
    }

    public static void ApiKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaximumApiKeyLength || key.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, $"An API key has 1–{MaximumApiKeyLength} characters without control characters.");
    }

    public static void Instructions(string? instructions)
    {
        if (instructions is not null && (instructions.Length is 0 or > MaximumInstructionsLength || instructions.Trim().Length == 0))
            throw new OperationFailure(FailureCode.InvalidArgument, $"Instructions have 1–{MaximumInstructionsLength} characters, or are omitted.");
    }

    public static bool IsRate(decimal rate) => rate is >= 0 and <= MaximumRate && rate.Scale <= 8;

    public static void Amount(decimal? amount)
    {
        if (amount is < 0 or > MaximumAmount || amount is { Scale: > 8 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Amounts are non-negative, at most one billion, with at most eight decimal places.");
    }
}
