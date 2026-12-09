using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Scripting.Engine;
using Corfedo.Contracts.Execution;
using Corfedo.Tools;
using Corfedo.Tools.Records;
using Microsoft.Extensions.Logging;

namespace Corfedo.Ai.Scripting.Calls;

/// <summary>
/// The tool calls of one script: the run's catalog tools through Gateway with the script call's run-bound authority, at most
/// <c>concurrency</c> at once and <c>allowed</c> in total: the per-script limit, or fewer when the run has fewer script calls left. Each
/// returned item gets a ref, which the record carries in place of a citation key: <c>ref:</c>, a random part generated for the script, a dot
/// and the item's number in 8 hex digits. Content the script reads cannot contain the random part, which exists only once the script runs,
/// so a ref in the script's output always names an item the script received. A busy or
/// unavailable failure is retried once. Failures reach the script as rejected promises with the code, message and retryable flag of a direct
/// call's failure; a tool call that throws fails as <c>internal</c> here, a file operation that throws fails as <c>internal</c> in the script engine.
/// File operations go to <see cref="Files"/> and count in the call summary, not in the call limits.
/// </summary>
internal sealed class ScriptCalls(IGateway gateway, InvocationAuthority authority, IReadOnlySet<string> tools, IReadOnlySet<string> direct,
    int perScript, int allowed, int concurrency, ILogger logger, CancellationToken cancellationToken) : IScriptHost
{
    private const int RefDigits = 8;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly JsonSerializerOptions Json = new(RecordDeclarations.Json) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly SemaphoreSlim _slots = new(concurrency);
    private readonly Lock _lock = new();
    private readonly List<ToolItem> _items = [];
    private readonly Dictionary<string, ToolStatistics> _statistics = new(StringComparer.Ordinal);
    private int _calls;

    /// <summary>What every ref of this script starts with; the item's number follows.</summary>
    public string RefPrefix { get; } = "ref:" + RandomNumberGenerator.GetHexString(16, lowercase: true) + ".";

    /// <summary>The length of every ref of this script.</summary>
    public int RefLength => RefPrefix.Length + RefDigits;

    /// <summary>The calls the script made within its allowance.</summary>
    public int Calls => Math.Min(Volatile.Read(ref _calls), allowed);

    /// <summary>The conversation's files as the script reaches them; null when the run has none.</summary>
    public ScriptFiles? Files { get; init; }

    public Type? Record(string tool) => tools.Contains(tool) ? ToolCatalog.Get(tool).Record : ScriptFiles.Record(tool);

    public void Faulted(string call, Exception error) =>
        logger.ScriptToolFailed(authority.Provenance.RunId, authority.Provenance.ToolInvocationId, call, error);

    public async Task<string> FileAsync(string operation, string arguments)
    {
        if (Files is null) return Error(ToolFailure.Of(FailureCode.InvalidArgument, "This run offers no files."));
        var started = Stopwatch.GetTimestamp();
        var (value, failure) = await Files.RunAsync(operation, arguments, this);
        Record(ScriptFiles.Prefix + operation, failure?.Code, Stopwatch.GetElapsedTime(started));
        return failure is null ? value! : Error(failure);
    }

    /// <summary>The number and item of the ref at <paramref name="start"/>, if a ref of an item the script received starts there.</summary>
    public (int Number, ToolItem Item)? Ref(string text, int start)
    {
        if (start + RefLength > text.Length || string.CompareOrdinal(text, start, RefPrefix, 0, RefPrefix.Length) != 0
            || !int.TryParse(text.AsSpan(start + RefPrefix.Length, RefDigits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number))
            return null;
        lock (_lock) return number >= 0 && number < _items.Count ? (number, _items[number]) : null;
    }

    public IReadOnlyList<(string Tool, ToolStatistics Statistics)> Statistics()
    {
        lock (_lock) return [.. _statistics.OrderByDescending(x => x.Value.Calls).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => (x.Key, x.Value))];
    }

    public async Task<string> CallAsync(string name, string arguments)
    {
        if (!tools.Contains(name)) return Error(Refused(name));
        if (Interlocked.Increment(ref _calls) > allowed)
            return Error(ToolFailure.Of(FailureCode.ResourceExhausted, allowed < perScript
                ? $"This run has no script calls left after {allowed} in this script; answer with what you have."
                : $"A script makes at most {perScript} calls; return what you have and continue in another script."));
        await _slots.WaitAsync(cancellationToken);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var (value, failure) = await AttemptAsync(name, arguments);
            if (failure is not null && failure.Retryable && failure.Code is "unavailable" or "resource_exhausted")
            {
                await Task.Delay(RetryDelay, cancellationToken);
                (value, failure) = await AttemptAsync(name, arguments);
            }
            Record(name, failure?.Code, Stopwatch.GetElapsedTime(started));
            return failure is null ? value! : Error(failure);
        }
        finally { _slots.Release(); }
    }

    private async Task<(string? Value, ToolFailure? Failure)> AttemptAsync(string name, string arguments)
    {
        ToolResult result;
        try { result = await ToolCalls.CallAsync(gateway, name, arguments, authority, cancellationToken); }
        catch (OperationFailure failure)
        {
            logger.ScriptToolRefused(authority.Provenance.RunId, authority.Provenance.ToolInvocationId, name, failure.Code, failure.Message);
            return (null, ToolFailures.Of(failure));
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.ScriptToolFailed(authority.Provenance.RunId, authority.Provenance.ToolInvocationId, name, error);
            return (null, ToolFailure.Of(FailureCode.Internal, "The tool failed."));
        }
        switch (result)
        {
            case ToolUnread unread: return (null, ToolFailures.Of(unread));
            case ToolUnresolved unresolved: return (null, ToolFailures.Of(unresolved));
        }
        var output = (ToolOutput)result;
        int first;
        lock (_lock) { first = _items.Count; _items.AddRange(output.Items); }
        var refs = Enumerable.Range(first, output.Items.Count).Select(x => RefPrefix + x.ToString("x8", CultureInfo.InvariantCulture)).ToArray();
        return ("{\"value\":" + RecordDeclarations.Serialize(output.Record(refs)) + "}", null);
    }

    // Tools of the run a script may not call: they wait for the caller or a subagent, which a script cannot outlive, or return an artifact,
    // which the agent reviews first.
    private ToolFailure Refused(string name) => name switch
    {
        CoreTools.RunScript => ToolFailure.Of(FailureCode.InvalidArgument, "A script cannot run another script."),
        CoreTools.Delegate => ToolFailure.Of(FailureCode.InvalidArgument, "delegate is called directly, not from a script; pass its answer to the next script."),
        FileTools.ReturnArtifact => ToolFailure.Of(FailureCode.InvalidArgument, "return_artifact is called directly, not from a script, once you have reviewed the file."),
        _ when direct.Contains(name) => ToolFailure.Of(FailureCode.InvalidArgument,
            $"{name} runs in the caller's application and is called directly, not from a script; pass its result to the next script."),
        _ => ToolFailure.Of(FailureCode.InvalidArgument, $"The tool {name} is not available in this run; tools: {string.Join(", ", tools.Order(StringComparer.Ordinal))}.")
    };

    private void Record(string tool, string? failure, TimeSpan duration)
    {
        lock (_lock)
        {
            if (!_statistics.TryGetValue(tool, out var statistics)) _statistics[tool] = statistics = new();
            statistics.Calls++;
            statistics.Duration += duration;
            if (failure is not null) statistics.Failures[failure] = statistics.Failures.GetValueOrDefault(failure) + 1;
        }
    }

    private static string Error(ToolFailure failure) => JsonSerializer.Serialize(new
    {
        error = new
        {
            code = failure.Code, message = failure.Message, retryable = failure.Retryable, currentRevision = failure.CurrentRevision, candidates = failure.Candidates,
            currentVersion = failure.CurrentVersion
        }
    }, Json);
}

/// <summary>The calls of one tool in a script: how many, their total duration and the failures by code.</summary>
internal sealed class ToolStatistics
{
    public int Calls { get; set; }
    public TimeSpan Duration { get; set; }
    public Dictionary<string, int> Failures { get; } = new(StringComparer.Ordinal);
}

internal static partial class ScriptCallsLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Script call {Invocation} ({Tool}) of run {Run} failed.")]
    internal static partial void ScriptToolFailed(this ILogger logger, Guid? run, Guid? invocation, string tool, Exception error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Script call {Invocation} ({Tool}) of run {Run} returned {Code}: {Detail}")]
    internal static partial void ScriptToolRefused(this ILogger logger, Guid? run, Guid? invocation, string tool, FailureCode code, string detail);
}
