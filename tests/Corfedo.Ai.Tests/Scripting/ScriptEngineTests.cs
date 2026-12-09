using Corfedo.Ai.Scripting.Engine;
using Corfedo.Ai.Scripting.Limits;
using Corfedo.Tools.Records;

namespace Corfedo.Ai.Tests.Scripting;

/// <summary>The script engine host: return values, records, failures with their locations, and the limits that stop hostile scripts.</summary>
[Trait("Category", "Unit")]
public sealed class ScriptEngineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Page = """
        {"value":{"status":"complete","causes":[],"ranked":true,"hits":[
          {"ref":"ref:0","repository":"example.test/acme/api","revision":"0123456789ab","path":"src/a.cs","excerpts":[{"startLine":3,"endLine":5,"text":"x","matchedLines":[4]}],"moreMatches":false},
          {"ref":"ref:1","repository":"example.test/acme/web","path":"src/b.cs","excerpts":[],"moreMatches":true}]}}
        """;

    private sealed class Host(Func<string, string, Task<string>>? call = null) : IScriptHost
    {
        public Task<string> CallAsync(string name, string arguments) => call?.Invoke(name, arguments) ?? Task.FromResult(Page);
        public Type? Record(string tool) => tool == "search_code" ? typeof(SearchCodeResult) : null;
        public Task<string> FileAsync(string operation, string arguments) => throw new NotSupportedException();
        public void Faulted(string call, Exception error) { }
    }

    private static async Task<ScriptRun> RunAsync(string code, IScriptHost? host = null, ScriptingOptions? options = null, LiveMemoryGuard? guard = null)
    {
        options ??= new() { WallTime = TimeSpan.FromSeconds(5) };
        using var owned = guard is null ? new LiveMemoryGuard(options, () => (0, 1)) : null;
        return await new ScriptEngine(options, guard ?? owned!).RunAsync(code, host ?? new Host(), options.WallTime, Ct);
    }

    [Fact]
    public async Task A_string_is_returned_as_is_anything_else_as_json_and_undefined_as_no_value()
    {
        Assert.Equal("text", (await RunAsync("return 'text';")).Value);
        Assert.Equal("""{"a":[1,2],"b":"c"}""", (await RunAsync("return { a: [1, 2], b: 'c' };")).Value);
        Assert.Null((await RunAsync("const x = 1;")).Value);
        Assert.Equal("2.5", (await RunAsync("return ss.median([1, 2, 3, 4]);")).Value);
    }

    [Fact]
    public async Task Console_lines_are_kept_with_their_level_up_to_the_limit()
    {
        var run = await RunAsync("console.log('a', {b: 1}); console.warn('w'); console.error(new Error('e').message); return 1;");
        Assert.Equal("a {\"b\":1}\nwarning: w\nerror: e\n", run.Console.Text);
        var many = await RunAsync("for (let i = 0; i < 100; i++) console.log('x'.repeat(100)); return 1;",
            options: new() { WallTime = TimeSpan.FromSeconds(5), ConsoleBytes = 1024 });
        Assert.EndsWith("[90 more console lines were dropped after 1 KiB; log less]\n", many.Console.Text);
    }

    // Records read like the declarations: declared fields, absent optional fields as undefined, an undeclared field as a TypeError naming the
    // type and its fields. Records serialize and spread as plain objects.
    [Fact]
    public async Task A_record_throws_on_an_undeclared_field_and_reads_declared_ones()
    {
        var run = await RunAsync("""
            const page = await tools.call('search_code', { query: 'q' });
            const hit = page.hits[1];
            return [page.hits.length, hit.revision === undefined, hit.symbol === undefined, page.hits[0].excerpts[0].matchedLines[0],
              JSON.stringify(hit).length > 10, Object.keys({ ...hit }).length, hit.hasOwnProperty('path')];
            """);
        Assert.Equal("[2,true,true,4,true,5,true]", run.Value);
        var unknown = await RunAsync("""
            const page = await tools.call('search_code', { query: 'q' });
            return page.hits[0].excerpts[0].lines;
            """);
        Assert.Equal(("script_failed", "TypeError: SearchExcerpt has no field \"lines\"; fields: startLine, endLine, text, matchedLines at line 2, column 8"),
            (unknown.Failure!.Code, unknown.Failure.Message));
        var file = await RunAsync("const page = await tools.call('search_code', {}); return page.hits.map(x => x.file);");
        Assert.StartsWith("TypeError: SearchHit has no field \"file\"; fields: ref, repository, revision, path, symbol, excerpts, moreMatches",
            file.Failure!.Message);
    }

    [Fact]
    public async Task A_failed_call_rejects_with_its_code_message_and_fields_and_can_be_caught()
    {
        var host = new Host((_, _) => Task.FromResult("""{"error":{"code":"stale_revision","message":"Read the current revision.","retryable":false,"currentRevision":"0123456789ab"}}"""));
        var run = await RunAsync("""
            try { await tools.call('read_file', { repository: 'api', path: 'a' }); }
            catch (e) { return [e instanceof Error, e.code, e.message, e.retryable, e.currentRevision]; }
            """, host);
        Assert.Equal("""[true,"stale_revision","Read the current revision.",false,"0123456789ab"]""", run.Value);
        var settled = await RunAsync("""
            const results = await Promise.allSettled([tools.call('read_file', {}), tools.call('read_file', {})]);
            return results.map(x => x.status + ':' + x.reason.code);
            """, host);
        Assert.Equal("""["rejected:stale_revision","rejected:stale_revision"]""", settled.Value);
    }

    [Fact]
    public async Task Syntax_errors_and_thrown_errors_name_the_line_and_column_of_the_code()
    {
        var typed = await RunAsync("const a = 1;\nconst b: number = 2;\nreturn b;");
        Assert.Equal(ScriptFailure.SyntaxError, typed.Failure!.Code);
        Assert.Contains("at line 2, column 8", typed.Failure.Message);
        Assert.EndsWith("Write plain JavaScript without TypeScript annotations.", typed.Failure.Message);
        var thrown = await RunAsync("const a = 1;\n\nthrow new RangeError('too far');");
        Assert.Equal((ScriptFailure.Failed, "RangeError: too far at line 3, column 7"), (thrown.Failure!.Code, thrown.Failure.Message));
        var awaited = await RunAsync("await tools.call('search_code', {});\nnull.x;");
        Assert.Equal(ScriptFailure.Failed, awaited.Failure!.Code);
        Assert.Contains("at line 2", awaited.Failure.Message);
        var value = await RunAsync("throw 'plain';");
        Assert.Equal((ScriptFailure.Failed, "plain"), (value.Failure!.Code, value.Failure.Message));
    }

    [Fact]
    public async Task Scripts_see_no_host_functions_clr_types_modules_or_timers()
    {
        var run = await RunAsync("""
            return [typeof __call, typeof __seal, typeof __console, typeof __text, typeof System, typeof importNamespace, typeof require,
              typeof setTimeout, typeof fetch, Object.isFrozen(tools)];
            """);
        Assert.Equal("""["undefined","undefined","undefined","undefined","undefined","undefined","undefined","undefined","undefined",true]""", run.Value);
    }

    // The hostile cases of the engine experiment: each stops with its own failure and the process carries on.
    [Theory]
    [InlineData("while (true) {}", ScriptFailure.TimedOut)]
    [InlineData("await new Promise(() => {});", ScriptFailure.TimedOut)]
    [InlineData("let s = 'x'; while (true) s += s;", ScriptFailure.AllocationExceeded)]
    [InlineData("const a = []; while (true) a.push({ x: 'y'.repeat(1000) });", ScriptFailure.AllocationExceeded)]
    [InlineData("await tools.call('search_code', {}); const a = []; while (true) a.push('z'.repeat(10000));", ScriptFailure.AllocationExceeded)]
    [InlineData("new ArrayBuffer(2 ** 31);", ScriptFailure.Failed)]
    [InlineData("new Array(1e9).fill(0);", ScriptFailure.AllocationExceeded)]
    [InlineData("/(a+)+$/.test('a'.repeat(40) + 'b');", ScriptFailure.RegexTimedOut)]
    public async Task Hostile_scripts_stop_with_a_failure(string code, string failure)
    {
        var run = await RunAsync(code, options: new()
        {
            WallTime = TimeSpan.FromSeconds(2), AllocationBytes = 64L << 20, RegexTime = TimeSpan.FromMilliseconds(200)
        });
        Assert.Equal(failure, run.Failure?.Code);
    }

    // The depth limit stops a recursion, or the stack guard first when the thread's stack holds fewer frames.
    [Fact]
    public async Task Unbounded_recursion_stops_without_ending_the_process()
    {
        var run = await RunAsync("function f() { return f() + 1; } f();");
        Assert.True(run.Failure is { Code: ScriptFailure.RecursionExceeded } or { Code: ScriptFailure.Failed, Message: "RangeError: Maximum call stack size exceeded at line 1, column 23" },
            run.Failure?.Message);
        Assert.Equal("1", (await RunAsync("return 1;")).Value);
    }

    [Fact]
    public async Task The_live_memory_guard_stops_running_scripts_as_retryable_resource_exhaustion()
    {
        var options = new ScriptingOptions { WallTime = TimeSpan.FromSeconds(5), LiveMemoryPercent = 50 };
        var live = 0L;
        using var guard = new LiveMemoryGuard(options, () => (Interlocked.Read(ref live), 100));
        // The engine runs synchronous code on the calling thread.
        var running = Task.Run(() => RunAsync("while (true) {}", options: options, guard: guard), Ct);
        await Task.Delay(200, Ct);
        Interlocked.Exchange(ref live, 60);
        guard.Sample();
        var run = await running;
        Assert.Equal((ScriptFailure.Busy, true), (run.Failure!.Code, run.Failure.Retryable));
    }
}
