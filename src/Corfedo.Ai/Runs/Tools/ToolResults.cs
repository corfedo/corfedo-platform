using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Corfedo.Ai.Runs.Tools;

/// <summary>The JSON of tool results as the model receives them, shared by the executor and the AI API writers of wait results.</summary>
internal static class ToolResults
{
    /// <summary>
    /// Compact JSON: snake_case names, absent values omitted. Results go to a model, never into HTML, so code characters and non-ASCII text
    /// stay unescaped and a result is about the size of what was read.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>A typed failure the model can act on: <c>{code, message, retryable}</c>, never exception text.</summary>
    public static string Failure(string code, string message, bool retryable = false, string? currentRevision = null, string? partialAnswer = null,
        string? console = null, string? calls = null, int? currentVersion = null) =>
        JsonSerializer.Serialize(new FailureContent
        {
            Code = code, Message = message, Retryable = retryable, CurrentRevision = currentRevision, CurrentVersion = currentVersion,
            PartialAnswer = partialAnswer, Console = console, Calls = calls
        }, Json);

    private sealed record FailureContent
    {
        public required string Code { get; init; }
        public required string Message { get; init; }
        public required bool Retryable { get; init; }
        public string? CurrentRevision { get; init; }
        public int? CurrentVersion { get; init; }
        // The last committed text of a subagent that timed out.
        public string? PartialAnswer { get; init; }
        // The console output and call summary of a failed script.
        public string? Console { get; init; }
        public string? Calls { get; init; }
    }
}
