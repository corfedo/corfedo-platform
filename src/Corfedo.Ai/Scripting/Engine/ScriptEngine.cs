using System.Reflection;
using System.Text.RegularExpressions;
using Acornima;
using Acornima.Ast;
using Corfedo.Ai.Scripting.Limits;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace Corfedo.Ai.Scripting.Engine;

/// <summary>
/// What a script's host functions do: run one tool call or file operation and give the record type of a tool's or file operation's result
/// (<c>files.read</c>).
/// </summary>
internal interface IScriptHost
{
    /// <summary>
    /// Runs a call with the tool's JSON arguments; returns <c>{"value": record}</c> or <c>{"error": {code, message, retryable, …}}</c> for a
    /// failed call. A call that throws or is cancelled reaches the script as a fixed internal error.
    /// </summary>
    Task<string> CallAsync(string name, string arguments);

    /// <summary>Runs a file operation (<c>list</c>, <c>read</c>, <c>write</c> or <c>edit</c>) with its JSON arguments; returns as a call does.</summary>
    Task<string> FileAsync(string operation, string arguments);

    Type? Record(string tool);

    /// <summary>Reports a call (the tool's name or <c>files.</c> and the operation) that threw; the script saw only a fixed internal error.</summary>
    void Faulted(string call, Exception error);
}

/// <summary>
/// Runs one script in a new Jint engine: strict mode, no CLR interop, and only host functions taking and returning strings. The script sees
/// <c>tools</c>, <c>files</c>, <c>console</c> and <c>ss</c> (simple-statistics). Its code is the body of an async function; the engine stops it at the
/// wall time, the allocation budget, the array length, the regular expression time, the recursion depth, the process's live memory guard
/// or cancellation.
/// </summary>
public sealed partial class ScriptEngine(ScriptingOptions options, LiveMemoryGuard memory)
{
    private static readonly Prepared<Script> Statistics = Prepare("simple-statistics.min.js");
    private static readonly Prepared<Script> Prelude = Prepare("prelude.js");

    /// <summary>Runs <paramref name="code"/> for at most <paramref name="wallTime"/>, at most the configured wall time.</summary>
    internal async Task<ScriptRun> RunAsync(string code, IScriptHost host, TimeSpan wallTime, CancellationToken cancellationToken)
    {
        wallTime = wallTime < options.WallTime ? wallTime : options.WallTime;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(wallTime);
        var console = new ScriptConsole(options.ConsoleBytes);
        try
        {
            using var engine = new Jint.Engine(o =>
            {
                o.Strict();
                o.LimitMemory(options.AllocationBytes);
                o.TimeoutInterval(wallTime);
                o.Constraints.PromiseTimeout = wallTime;
                o.CancellationToken(deadline.Token);
                o.LimitRecursion(options.RecursionDepth);
                // A recursion the depth limit cannot see, or one deeper than the thread's stack holds, fails as a RangeError instead of
                // ending the process.
                o.Constraints.StackOverflowGuard = true;
                o.Constraints.MaxArraySize = options.ArrayLength;
                o.Constraints.RegexTimeout = options.RegexTime;
                o.Constraint(memory.Constraint());
                o.ExperimentalFeatures = ExperimentalFeature.TaskInterop;
                o.Interop.AllowGetType = false;
                o.Interop.AllowSystemReflection = false;
                o.Interop.AllowWrite = false;
            });
            var records = new RecordProxies(engine);
            engine.SetValue("__call", new Func<string, string, Task<string>>((name, arguments) =>
                Guarded(host, name, () => host.CallAsync(name, arguments), ToolFailed)));
            engine.SetValue("__file", new Func<string, string, Task<string>>((operation, arguments) =>
                Guarded(host, "files." + operation, () => host.FileAsync(operation, arguments), FileFailed)));
            engine.SetValue("__seal", new Func<JsValue, string, JsValue>((value, tool) => records.Seal(value, host.Record(tool))));
            engine.SetValue("__console", new Action<string, string>(console.Write));
            engine.Execute(Statistics);
            engine.Execute(Prelude);
            var text = engine.GetValue("__text");
            engine.Global.Delete("__text");
            var value = await engine.EvaluateAsync("(async () => {\n" + code + "\n})()", "script.js", deadline.Token);
            value = await value.UnwrapIfPromiseAsync(deadline.Token);
            return new()
            {
                Value = value.IsUndefined() ? null : value.IsString() ? value.AsString() : engine.Invoke(text, value).AsString(), Console = console
            };
        }
        catch (Exception error) when (Stopped(error, cancellationToken, deadline.Token) is { } failure)
        {
            return new() { Failure = failure, Console = console };
        }
    }

    // A failure of the script itself or a limit it reached. The caller's cancellation propagates.
    private ScriptFailure? Stopped(Exception error, CancellationToken caller, CancellationToken deadline)
    {
        if (caller.IsCancellationRequested) return null;
        return error switch
        {
            LiveMemoryExceededException => ScriptFailure.Of(ScriptFailure.Busy,
                "Scripts were stopped because this server is low on memory; run the script again shortly.", retryable: true),
            RegexMatchTimeoutException => ScriptFailure.Of(ScriptFailure.RegexTimedOut,
                $"A regular expression ran longer than {options.RegexTime.TotalSeconds:0.#} seconds; make it simpler or match less text."),
            _ when deadline.IsCancellationRequested || error is TimeoutException or ExecutionCanceledException => ScriptFailure.Of(ScriptFailure.TimedOut,
                $"The script ran longer than {options.WallTime.TotalSeconds:0} seconds; make fewer calls or split the work into several scripts."),
            MemoryLimitExceededException => ScriptFailure.Of(ScriptFailure.AllocationExceeded,
                $"The script allocated more than {options.AllocationBytes >> 20} MiB; keep less data at once and return less."),
            RecursionDepthOverflowException => ScriptFailure.Of(ScriptFailure.RecursionExceeded,
                $"The script nested calls deeper than {options.RecursionDepth}; use a loop instead of recursion."),
            ParseErrorException parse => ScriptFailure.Of(ScriptFailure.SyntaxError,
                $"{parse.Description} at line {Line(parse.LineNumber)}, column {parse.Column}. Write plain JavaScript without TypeScript annotations."),
            PromiseRejectedException rejected => Thrown(rejected.RejectedValue),
            JavaScriptException thrown => Thrown(thrown.Error, thrown.Location),
            _ => null
        };
    }

    private static ScriptFailure Thrown(JsValue error, SourceLocation? location = null)
    {
        var message = error is JsError ? error.Get("name") + ": " + error.Get("message") : error.ToString();
        // Code that does not parse fails before it runs, with its location in the message.
        if (error is JsError && ParseLocation().Match(message) is { Success: true } parse)
            return ScriptFailure.Of(ScriptFailure.SyntaxError, $"{parse.Groups[1].ValueSpan} at line {Line(int.Parse(parse.Groups[2].ValueSpan))}, column "
                + $"{parse.Groups[3].ValueSpan}. Write plain JavaScript without TypeScript annotations.");
        // The stack's first frame in the script locates the error; the code starts on the wrapper's second line.
        var frame = error is JsError && error.Get("stack") is { } stack && stack.IsString() ? ScriptFrame().Match(stack.AsString()) : null;
        var (line, column) = frame is { Success: true } ? (int.Parse(frame.Groups[1].ValueSpan), int.Parse(frame.Groups[2].ValueSpan))
            : location is { } at && at.SourceFile == "script.js" ? (at.Start.Line, at.Start.Column + 1) : (0, 0);
        return ScriptFailure.Of(ScriptFailure.Failed, line > 1 ? $"{message} at line {Line(line)}, column {column}" : message);
    }

    // A host task that throws or is cancelled settles as a fixed failure record, so the script's await rejects with a JavaScript error: the
    // engine would reject it with the .NET exception itself, whose members the script could read and call. A cancellation is the run's own
    // stopping, which the engine reports once it checks its cancellation token; anything else is reported to the host.
    private static async Task<string> Guarded(IScriptHost host, string call, Func<Task<string>> run, string failure)
    {
        try { return await run(); }
        catch (Exception error)
        {
            if (error is not OperationCanceledException) host.Faulted(call, error);
            return failure;
        }
    }

    private const string ToolFailed = """{"error":{"code":"internal","message":"The tool failed.","retryable":false}}""",
        FileFailed = """{"error":{"code":"internal","message":"The file operation failed.","retryable":false}}""";

    private static int Line(int wrapped) => Math.Max(1, wrapped - 1);

    private static Prepared<Script> Prepare(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Corfedo.Ai.Scripting." + name)!;
        using var reader = new StreamReader(stream);
        return Jint.Engine.PrepareScript(reader.ReadToEnd(), name);
    }

    [GeneratedRegex(@"script\.js:(\d+):(\d+)")]
    private static partial Regex ScriptFrame();

    [GeneratedRegex(@"^SyntaxError: (.*) \(script\.js:(\d+):(\d+)\)$")]
    private static partial Regex ParseLocation();
}

/// <summary>A script's return value as text (absent for <c>undefined</c>) or its failure, with its console output either way.</summary>
internal sealed record ScriptRun
{
    public string? Value { get; init; }
    public ScriptFailure? Failure { get; init; }
    public required ScriptConsole Console { get; init; }
}

/// <summary>A script that stopped: a code the model can act on, a message with the line and column of a thrown error, and whether to retry.</summary>
internal sealed record ScriptFailure
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public bool Retryable { get; init; }

    public static ScriptFailure Of(string code, string message, bool retryable = false) => new() { Code = code, Message = message, Retryable = retryable };

    public const string Failed = "script_failed", SyntaxError = "script_syntax_error", TimedOut = "script_timed_out",
        AllocationExceeded = "script_allocation_exceeded", RecursionExceeded = "script_recursion_exceeded", RegexTimedOut = "script_regex_timed_out",
        TooLarge = "script_too_large",
        Busy = "resource_exhausted";
}
