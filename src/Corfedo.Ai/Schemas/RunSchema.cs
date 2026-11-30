using Corvus.Text.Json;
using Corvus.Text.Json.RuntimeEvaluator;
using Corfedo.Contracts.Execution;

namespace Corfedo.Ai.Schemas;

/// <summary>
/// A JSON Schema 2020-12 document a run carries: a client tool's parameters or a run's output schema. A schema is compiled for each use
/// and kept in no process-wide cache. Only references within the document and to the standard metaschemas resolve; files and network
/// locations never do. Regular expressions follow ECMA-262, are interpreted rather than compiled, and a match that runs longer than the
/// timeout fails the validation. <c>format</c> is an annotation, as 2020-12 specifies.
/// </summary>
internal sealed class RunSchema : IDisposable
{
    public const string Dialect = "https://json-schema.org/draft/2020-12/schema";
    // Errors reported for one invalid value; the model and callers correct a value from the first few.
    private const int MaximumErrors = 8;

    private static readonly JsonSchemaEvaluatorOptions Options = new()
    {
        DefaultDialect = JsonSchemaDialect.Draft202012, CompileRegularExpressions = false, RegexMatchTimeout = TimeSpan.FromMilliseconds(250)
    };
    // The metaschema is compiled once; evaluation is serialized, because schemas are checked rarely (at run start).
    private static readonly Lazy<JsonSchemaEvaluator> Metaschema = new(() => JsonSchemaEvaluator.CompileFromUri(Dialect, Options));
    private static readonly Lock MetaschemaGate = new();

    private readonly JsonSchemaEvaluator evaluator;

    private RunSchema(JsonSchemaEvaluator evaluator) => this.evaluator = evaluator;

    /// <summary>
    /// Compiles a schema after checking it against the 2020-12 metaschema; a schema that names another dialect, is not valid or has a
    /// reference that does not resolve within itself fails with <see cref="FailureCode.InvalidArgument"/> and <paramref name="subject"/>
    /// in the message.
    /// </summary>
    public static RunSchema Compile(string schema, string subject)
    {
        IReadOnlyList<string>? errors;
        try
        {
            lock (MetaschemaGate) errors = Errors(Metaschema.Value, schema);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or JsonException)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, $"{subject} is not JSON.");
        }
        if (errors is not null) throw new OperationFailure(FailureCode.InvalidArgument, $"{subject} is not a JSON Schema: {string.Join(" ", errors)}");
        using (var document = System.Text.Json.JsonDocument.Parse(schema))
            if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && document.RootElement.TryGetProperty("$schema", out var dialect)
                && dialect.GetString() != Dialect)
                throw new OperationFailure(FailureCode.InvalidArgument, $"{subject} uses JSON Schema 2020-12 ({Dialect}).");
        try { return new(JsonSchemaEvaluator.Compile(schema, Options)); }
        catch (JsonSchemaCompilationException error)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, $"{subject} cannot be used: {error.Message}");
        }
    }

    /// <summary>The first errors of a value that does not conform, each with its location; null when it conforms.</summary>
    public IReadOnlyList<string>? Errors(string value) => Errors(evaluator, value);

    public void Dispose() => evaluator.Dispose();

    // A value that is not JSON, nests beyond the reader's depth or meets the regular expression timeout does not conform.
    private static IReadOnlyList<string>? Errors(JsonSchemaEvaluator evaluator, string value)
    {
        using var results = JsonSchemaResultsCollector.CreateUnrented(JsonSchemaResultsLevel.Detailed, 16);
        try
        {
            if (evaluator.Evaluate(value, results)) return null;
        }
        // The evaluator's reader reports malformed JSON with its own exception type, not System.Text.Json's.
        catch (Exception error) when (error is System.Text.Json.JsonException or JsonException) { return ["The value is not JSON or nests too deeply."]; }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return ["A pattern took too long to match."]; }
        List<string> errors = [];
        foreach (var result in results.EnumerateResults())
        {
            var message = result.GetMessageText();
            // Each failing keyword is reported, not the subschema results that only say a subschema failed.
            if (result.IsMatch || message.Length == 0 || message.StartsWith("The value was expected to match the subschema", StringComparison.Ordinal)) continue;
            var location = result.GetDocumentEvaluationLocationText();
            errors.Add($"At {(location.Length == 0 ? "/" : location)}: {message}");
            if (errors.Count == MaximumErrors) break;
        }
        return errors.Count == 0 ? ["The value does not conform to the schema."] : errors;
    }
}
