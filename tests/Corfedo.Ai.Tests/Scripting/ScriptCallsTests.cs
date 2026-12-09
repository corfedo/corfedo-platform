using System.Data.Common;
using System.Text.Json;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Scripting.Calls;
using Corfedo.Ai.Scripting.Engine;
using Corfedo.Ai.Scripting.Limits;
using Corfedo.Ai.Scripting.Results;
using Corfedo.Ai.Scripting.Tool;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Ai.Tests.Scripting;

/// <summary>
/// A script's tool calls and what the model receives: refs of the items it returned, the tools it may not call, the call limits, the retry of a
/// busy call, the result limit and a file operation that throws.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ScriptCallsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] Catalog = ["list_repositories", "list_tree"];

    /// <summary>
    /// A Gateway that lists the requested directory, one item per call, after the given outcomes (null for a listing), and records how many calls
    /// ran at once.
    /// </summary>
    private sealed class Directories(params FailureCode?[] outcomes) : IGateway
    {
        private readonly Queue<FailureCode?> _outcomes = new(outcomes);
        private int _running;
        public int Received;
        public int MostAtOnce;
        public TimeSpan Delay { get; init; }

        public async ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Received);
            var running = Interlocked.Increment(ref _running);
            lock (_outcomes) MostAtOnce = Math.Max(MostAtOnce, running);
            try
            {
                await Task.Delay(Delay, cancellationToken);
                lock (_outcomes)
                    if (_outcomes.TryDequeue(out var outcome) && outcome is { } failure) throw new OperationFailure(failure, "failed");
                var request = (ListCodeTreeRequest)(object)operation;
                return (T)(object)new ListCodeTreeResponse
                {
                    Status = CodeReadStatus.Found, RepositoryId = 7, Repository = request.Repository.Repository!, Revision = new string('a', 40),
                    Entries = [new() { Path = request.Directory + "/a.cs", Directory = false, SizeBytes = 10 }]
                };
            }
            finally { Interlocked.Decrement(ref _running); }
        }

        public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    // A list_tree call of the directory, as a script writes it.
    private static string List(string directory) => $"tools.call('list_tree', {{ repository: 'example.test/acme/api', directory: '{directory}' }})";

    private static readonly InvocationAuthority Authority = new()
    {
        ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Permissions = DelegatedPermissions.ActiveAll, Selection = ResourceSelection.All,
        ValidUntil = DateTimeOffset.UtcNow.AddMinutes(5), ContinuityId = Guid.NewGuid(),
        Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Ai, Origin = InvocationChannel.Browser, RunId = Guid.NewGuid(),
            ToolInvocationId = Guid.NewGuid() }
    };

    private static ScriptCalls Calls(IGateway gateway, int allowed = 1000, int perScript = 1000, string[]? direct = null) =>
        new(gateway, Authority, Catalog.ToHashSet(), (direct ?? ["run_script", "delegate"]).ToHashSet(), perScript, allowed, concurrency: 8,
            NullLogger.Instance, Ct);

    private static async Task<ScriptContent> RunAsync(string code, ScriptCalls calls)
    {
        var options = new ScriptingOptions { WallTime = TimeSpan.FromSeconds(10) };
        using var guard = new LiveMemoryGuard(options, () => (0, 1));
        var run = await new ScriptEngine(options, guard).RunAsync(code, calls, options.WallTime, Ct);
        return ScriptResults.Render(run, calls, options.ResultBytes);
    }

    private static (string, IReadOnlyList<ToolItem>, IReadOnlyList<(int, int)>) Parts(ScriptContent content) =>
        (content.Content, content.Items, content.Citations);

    // Every item a call returns has a ref; only those the script returned name evidence, each once in order of appearance, and each ref is
    // taken out of the content with its offset.
    [Fact]
    public async Task Refs_name_the_items_the_script_returned()
    {
        var calls = Calls(new Directories());
        var (content, items, citations) = Parts(await RunAsync($"""
            const a = await {List("a")};
            const b = await {List("b")};
            const c = await {List("c")};
            return [c.ref, a.ref, c.ref].join(' ');
            """, calls));
        Assert.StartsWith("  \ncalls: list_tree 3 in ", content);
        Assert.Equal(["c", "a"], items.Select(x => x.Path!));
        Assert.All(items, x => Assert.Equal((ToolItemKind.Directory, "example.test/acme/api"), (x.Kind, x.Repository)));
        Assert.Equal([(0, 0), (1, 1), (2, 0)], citations);
        Assert.Equal(3, calls.Calls);
    }

    // Text that looks like a ref without the script's random part is content: it stays as is and names no item. A ref ends after its fixed
    // length, so digits written right after it stay text.
    [Fact]
    public async Task Text_like_a_ref_stays_content()
    {
        var (content, items, citations) = Parts(await RunAsync($$"""
            const a = await {{List("a")}};
            return `const x = {ref:0}; ref:00000000 ${a.ref}7`;
            """, Calls(new Directories())));
        Assert.StartsWith("const x = {ref:0}; ref:00000000 7\ncalls: list_tree 1 in ", content);
        Assert.Equal("a", Assert.Single(items).Path);
        Assert.Equal([(32, 0)], citations);
    }

    // run_script, delegate and the caller's tools are called directly; a tool the run does not offer is named with the tools a script may call.
    [Fact]
    public async Task Tools_a_script_may_not_call_reject_with_the_reason()
    {
        var gateway = new Directories();
        var content = (await RunAsync("""
            const names = ['run_script', 'delegate', 'open_editor', 'read_file'];
            const settled = await Promise.allSettled(names.map(name => tools.call(name, {})));
            return settled.map(x => `${x.reason.code}: ${x.reason.message}`).join('\n');
            """, Calls(gateway, direct: ["run_script", "delegate", "open_editor"]))).Content;
        Assert.Equal("""
            invalid_argument: A script cannot run another script.
            invalid_argument: delegate is called directly, not from a script; pass its answer to the next script.
            invalid_argument: open_editor runs in the caller's application and is called directly, not from a script; pass its result to the next script.
            invalid_argument: The tool read_file is not available in this run; tools: list_repositories, list_tree.
            calls: none

            """.ReplaceLineEndings("\n"), content);
        Assert.Equal(0, gateway.Received);
    }

    // Calls beyond the script's allowance reject without reaching Gateway; the message says whether the run or the script ran out.
    [Fact]
    public async Task Calls_beyond_the_allowance_reject_as_resource_exhausted()
    {
        var code = $$"""
            const settled = await Promise.allSettled([1, 2, 3].map(() => {{List("a")}}));
            return settled.map(x => x.status === 'fulfilled' ? 'ok' : `${x.reason.code} ${x.reason.retryable}: ${x.reason.message}`).join('\n');
            """;
        var gateway = new Directories();
        var calls = Calls(gateway, allowed: 2);
        var content = (await RunAsync(code, calls)).Content;
        Assert.StartsWith("ok\nok\nresource_exhausted false: This run has no script calls left after 2 in this script; answer with what you have.\n", content);
        Assert.Equal((2, 2), (gateway.Received, calls.Calls));

        var limited = Calls(new Directories(), allowed: 2, perScript: 2);
        Assert.Contains("A script makes at most 2 calls; return what you have and continue in another script.", (await RunAsync(code, limited)).Content);
    }

    // At most the configured number of calls run at once; the rest wait.
    [Fact]
    public async Task At_most_eight_calls_run_at_once()
    {
        var gateway = new Directories { Delay = TimeSpan.FromMilliseconds(50) };
        var content = (await RunAsync($$"""
            const pages = await Promise.all(Array.from({ length: 20 }, () => {{List("a")}}));
            return pages.length;
            """, Calls(gateway))).Content;
        Assert.StartsWith("20\n", content);
        Assert.Equal((20, 8), (gateway.Received, gateway.MostAtOnce));
    }

    // A busy or unavailable call is retried once; a second failure reaches the script, and the summary counts failures by code.
    [Fact]
    public async Task A_busy_call_is_retried_once()
    {
        var gateway = new Directories(FailureCode.Unavailable, null, FailureCode.ResourceExhausted, FailureCode.ResourceExhausted);
        var content = (await RunAsync($$"""
            const first = await {{List("a")}};
            const second = await {{List("b")}}.catch(error => `${error.code} ${error.retryable}`);
            return `${first.path} ${second}`;
            """, Calls(gateway))).Content;
        Assert.Matches(@"^a resource_exhausted true\ncalls: list_tree 2 in \d+\.\d s \(resource_exhausted 1\)\n$", content);
        Assert.Equal(4, gateway.Received);
    }

    // The result is cut at its limit without cutting a ref in two; a ref that fits is kept whole.
    [Fact]
    public async Task A_long_result_is_cut_at_the_limit_and_keeps_whole_refs()
    {
        var calls = Calls(new Directories());
        await RunAsync($"for (let i = 0; i < 12; i++) await {List("a")};", calls);
        var reference = calls.RefPrefix + "0000000b";
        var padding = new string('x', 1024 - 5);
        var run = new ScriptRun { Value = padding + reference + " and more", Console = new(1024) };
        var (content, items, _) = Parts(ScriptResults.Render(run, calls, 1024));
        Assert.StartsWith(padding + "\n[the result was cut at 1 KiB; return less]\ncalls: list_tree 12 in ", content);
        Assert.Empty(items);
        var whole = ScriptResults.Render(run with { Value = padding[reference.Length..] + reference + " and more" }, calls, 1024);
        Assert.Single(whole.Items);
        Assert.Equal([(1024 - 5 - reference.Length, 0)], whole.Citations);
    }

    // The example in run_script's description runs against search_code records.
    [Fact]
    public async Task The_description_example_runs()
    {
        var description = RunScriptTool.Declare(CoreTools.CatalogTools).Description!;
        var example = description[(description.IndexOf("Example:\n", StringComparison.Ordinal) + "Example:\n".Length)..];
        var options = new ScriptingOptions { WallTime = TimeSpan.FromSeconds(10) };
        using var guard = new LiveMemoryGuard(options, () => (0, 1));
        var run = await new ScriptEngine(options, guard).RunAsync(example, new SearchHost(), options.WallTime, Ct);
        Assert.Null(run.Failure);
        using var result = JsonDocument.Parse(run.Value!);
        Assert.Equal((2, 2), (result.RootElement.GetProperty("repositories").GetInt32(), result.RootElement.GetProperty("median").GetInt32()));
    }

    // A file operation whose database cannot be reached rejects as an ordinary error the script catches; the exception is logged once with the
    // run's identifiers.
    [Fact]
    public async Task A_database_failure_in_a_file_operation_rejects_as_an_internal_error()
    {
        var options = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create("Host=db.invalid"))
            .AddInterceptors(new Unreachable()).Options;
        await using var db = new CorfedoDbContext(options, new() { Kind = DatabaseAccessKind.Tenant, TenantId = Authority.TenantId, ActorId = Authority.ActorId });
        var log = new CapturedLog();
        var (run, invocation) = (Authority.Provenance.RunId!.Value, Authority.Provenance.ToolInvocationId!.Value);
        var calls = new ScriptCalls(new Directories(), Authority, Catalog.ToHashSet(), new HashSet<string>(), 1000, 1000, concurrency: 8, log, Ct)
        {
            Files = new ScriptFiles(db, Authority.TenantId, run, invocation, AgentScriptFiles.Read, TimeProvider.System, Ct)
        };
        var content = (await RunAsync("""
            try { await files.list({}); }
            catch (e) { return [e instanceof Error, e.code, e.message, e.retryable]; }
            """, calls)).Content;
        Assert.StartsWith("""[true,"internal","The file operation failed.",false]""" + "\n", content);
        var (level, message, error) = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal($"Script call {invocation} (files.list) of run {run} failed.", message);
        Assert.IsType<Unreachable.Refused>(error);
    }

    // Fails every connection to the database before it is opened, as a database that cannot be reached does.
    private sealed class Unreachable : DbConnectionInterceptor
    {
        public sealed class Refused() : DbException("The database refused the connection.");

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) => throw new Refused();
    }

    private sealed class CapturedLog : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class SearchHost : IScriptHost
    {
        public Task<string> CallAsync(string name, string arguments) => Task.FromResult("""
            {"value":{"status":"complete","causes":[],"ranked":true,"hits":[
              {"ref":"ref:0","repository":"example.test/acme/api","revision":"0123456789ab","path":"src/a.cs","excerpts":[],"moreMatches":false},
              {"ref":"ref:1","repository":"example.test/acme/web","revision":"0123456789ab","path":"src/b.cs","excerpts":[],"moreMatches":false}]}}
            """);

        public Type? Record(string tool) => ToolCatalog.Get(tool).Record;
        public Task<string> FileAsync(string operation, string arguments) => throw new NotSupportedException();
        public void Faulted(string call, Exception error) { }
    }

    [Fact]
    public void Script_item_kinds_match_tool_item_kinds()
    {
        Assert.Equal(Enum.GetNames<ToolItemKind>(), Enum.GetNames<AgentScriptItemKind>());
        Assert.Equal(Enum.GetValues<ToolItemKind>().Select(x => (int)x), Enum.GetValues<AgentScriptItemKind>().Select(x => (int)x));
    }
}
