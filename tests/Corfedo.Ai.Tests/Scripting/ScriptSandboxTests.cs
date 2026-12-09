using System.Text.Json;
using Corfedo.Ai.Scripting.Engine;
using Corfedo.Ai.Scripting.Limits;
using Corfedo.Tools.Records;

namespace Corfedo.Ai.Tests.Scripting;

/// <summary>
/// The sandbox boundary of a script: no value it can hold, from the globals, host function results, records or failed calls, exposes a CLR
/// type or a .NET member, arguments reach the host only as text, a host task that throws or is cancelled rejects with a fixed JavaScript error,
/// and built-in string operations on malformed text end inside the script instead of escaping the engine.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ScriptSandboxTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Page = """
        {"value":{"status":"complete","causes":[],"ranked":true,"hits":[
          {"ref":"ref:0","repository":"example.test/acme/api","path":"src/a.cs","excerpts":[{"startLine":3,"endLine":5,"text":"x","matchedLines":[4]}],"moreMatches":false}]}}
        """;

    private const string Failure = """{"error":{"code":"not_found","message":"No such file.","retryable":false}}""";

    // Walks every value reachable from the roots through own string-keyed properties and prototypes, and lists each member a CLR object, a
    // System.Type or a delegate would expose. JavaScript values have none of them.
    private const string Walk = """
        function clrMembers(roots) {
          const names = ['GetType', 'InvokeMember', 'Invoke', 'DynamicInvoke', 'CreateInstance', 'CreateDelegate', 'GetMethod', 'GetMember',
            'MakeGenericType', 'GetHashCode', 'Equals', 'ToString', 'FullName', 'AssemblyQualifiedName', 'Assembly', 'TypeHandle', 'Method',
            'Target', 'Enumerator', 'KeyCollection', 'ValueCollection', 'Data', 'InnerException', 'InnerExceptions', 'StackTrace', 'TargetSite'];
          const seen = new Set();
          const queue = [...roots];
          const found = [];
          for (let i = 0; i < queue.length; i++) {
            const [path, value] = queue[i];
            if (value === null || (typeof value !== 'object' && typeof value !== 'function') || seen.has(value)) continue;
            seen.add(value);
            for (const name of names) {
              let member;
              try { member = value[name]; } catch { continue; }
              if (member !== undefined) found.push(path + '.' + name + ': ' + typeof member);
            }
            let keys = [];
            try { keys = Reflect.ownKeys(value); } catch { }
            for (const key of keys) {
              if (typeof key === 'symbol') continue;
              try { queue.push([path + '.' + key, value[key]]); } catch { }
            }
            try { queue.push([path + '.__proto__', Object.getPrototypeOf(value)]); } catch { }
          }
          return { visited: seen.size, found };
        }

        """;

    // Records each call's arguments and each reported fault; by default a call returns a page of search_code hits and a file operation fails.
    private sealed class Host(Func<string, Task<string>>? call = null, Func<string, Task<string>>? file = null) : IScriptHost
    {
        public List<string> Arguments { get; } = [];
        public List<(string Call, Exception Error)> Faults { get; } = [];

        public Task<string> CallAsync(string name, string arguments)
        {
            lock (Arguments) Arguments.Add(name + " " + arguments);
            return call?.Invoke(name) ?? Task.FromResult(Page);
        }

        public Task<string> FileAsync(string operation, string arguments)
        {
            lock (Arguments) Arguments.Add("files." + operation + " " + arguments);
            return file?.Invoke(operation) ?? Task.FromResult(Failure);
        }

        public Type? Record(string tool) => tool == "search_code" ? typeof(SearchCodeResult) : null;

        public void Faulted(string call, Exception error)
        {
            lock (Faults) Faults.Add((call, error));
        }
    }

    // A host whose calls fault and whose file operations are cancelled.
    private static Host Failing() => new(_ => Task.FromException<string>(new InvalidOperationException("Connection to db-7 refused.")),
        _ => Task.FromCanceled<string>(new CancellationToken(canceled: true)));

    private static async Task<ScriptRun> RunAsync(string code, IScriptHost? host = null, CancellationToken? cancellationToken = null, TimeSpan? wallTime = null)
    {
        var options = new ScriptingOptions { WallTime = wallTime ?? TimeSpan.FromSeconds(10) };
        using var guard = new LiveMemoryGuard(options, () => (0, 1));
        return await new ScriptEngine(options, guard).RunAsync(code, host ?? new Host(), options.WallTime, cancellationToken ?? Ct);
    }

    private static async Task<(int Visited, string[] Found)> WalkAsync(string code, IScriptHost? host = null)
    {
        var run = await RunAsync(Walk + code, host);
        Assert.Null(run.Failure?.Message);
        using var result = JsonDocument.Parse(run.Value!);
        return (result.RootElement.GetProperty("visited").GetInt32(),
            [.. result.RootElement.GetProperty("found").EnumerateArray().Select(x => x.GetString()!)]);
    }

    [Fact]
    public async Task No_value_reachable_from_the_globals_exposes_clr_members()
    {
        var (visited, found) = await WalkAsync("return clrMembers([['globalThis', globalThis]]);");
        Assert.Empty(found);
        // The walk reached the built-ins, simple-statistics and the prelude's objects.
        Assert.True(visited > 1000, $"visited {visited}");
    }

    [Fact]
    public async Task Promises_records_and_failures_of_host_functions_expose_no_clr_members()
    {
        var (visited, found) = await WalkAsync("""
            const pending = tools.call('search_code', { query: 'q' });
            const page = await pending;
            const reading = files.read({ path: 'a.md' });
            let failure;
            try { await reading; } catch (e) { failure = e; }
            return clrMembers([['pending', pending], ['page', page], ['hit', page.hits[0]], ['excerpt', page.hits[0].excerpts[0]],
              ['reading', reading], ['failure', failure], ['tools.call', tools.call], ['files.read', files.read], ['console.log', console.log],
              ['ss.mean', ss.mean], ['AsyncFunction', (async () => {}).constructor]]);
            """);
        Assert.Empty(found);
        Assert.True(visited > 100, $"visited {visited}");
    }

    // A host function's task that faults or is cancelled rejects the script's await; the rejection holds no CLR exception.
    [Fact]
    public async Task A_faulted_or_canceled_host_task_rejects_with_no_clr_members()
    {
        var (_, found) = await WalkAsync("""
            const failures = [];
            for (const attempt of [() => tools.call('search_code', {}), () => files.list({})]) {
              try { await attempt(); failures.push('resolved'); } catch (e) { failures.push(e); }
            }
            return clrMembers([['faulted', failures[0]], ['canceled', failures[1]]]);
            """, Failing());
        Assert.Empty(found);
    }

    // The error has a fixed message and code, and its stack has frames of the script and the prelude only: no .NET type, member or message.
    // The host's report receives the exception of a fault, not of a cancellation.
    [Fact]
    public async Task A_failed_host_call_rejects_with_a_fixed_error_without_the_hosts_stack()
    {
        var host = Failing();
        var run = await RunAsync("""
            const errors = [];
            for (const attempt of [() => tools.call('search_code', {}), () => files.list({})]) {
              try { await attempt(); } catch (e) { errors.push({ fields: [e instanceof Error, e.name, e.code, e.message, e.retryable], stack: e.stack }); }
            }
            return errors;
            """, host);
        Assert.Null(run.Failure);
        using var result = JsonDocument.Parse(run.Value!);
        Assert.Equal(["""[true,"Error","internal","The tool failed.",false]""", """[true,"Error","internal","The file operation failed.",false]"""],
            result.RootElement.EnumerateArray().Select(x => x.GetProperty("fields").GetRawText()));
        foreach (var stack in result.RootElement.EnumerateArray().Select(x => x.GetProperty("stack").GetString()!))
        {
            var frames = stack.Split('\n')[1..];
            Assert.NotEmpty(frames);
            Assert.All(frames, x => Assert.Matches(@"^\s+at (.* \()?(prelude|script)\.js:\d+:\d+\)?$", x));
            Assert.DoesNotContain("Exception", stack);
            Assert.DoesNotContain("db-7", stack);
        }
        var (call, error) = Assert.Single(host.Faults);
        Assert.Equal(("search_code", "Connection to db-7 refused."), (call, error.Message));
    }

    // A rejection the script does not catch fails the script with the fixed message, not the exception's text.
    [Fact]
    public async Task An_uncaught_failed_host_call_fails_the_script_with_the_fixed_message()
    {
        var run = await RunAsync("const a = 1;\nconst page = await tools.call('search_code', {});\nreturn page;", Failing());
        Assert.Equal((ScriptFailure.Failed, "Error: The tool failed."), (run.Failure?.Code, run.Failure?.Message));
    }

    // A file operation that throws, before or after it returns its task, rejects like a failed call.
    [Fact]
    public async Task A_failed_file_operation_rejects_with_a_fixed_error()
    {
        var host = new Host(file: operation => operation == "read" ? throw new IOException("Disk full.") : Task.FromException<string>(new IOException("Disk full.")));
        var run = await RunAsync("""
            const messages = [];
            for (const attempt of [() => files.read({ path: 'a.md' }), () => files.list({})]) {
              try { await attempt(); } catch (e) { messages.push(`${e.code}: ${e.message}`); }
            }
            return messages;
            """, host);
        Assert.Equal("""["internal: The file operation failed.","internal: The file operation failed."]""", run.Value);
        Assert.Equal(["files.read", "files.list"], host.Faults.Select(x => x.Call));
    }

    // A script that reads .NET members off a caught failure fails as a script: nothing it does with the error leaves RunAsync as an exception.
    [Fact]
    public async Task Reading_dotnet_members_of_a_failure_fails_inside_the_script()
    {
        var run = await RunAsync("""
            try { await tools.call('search_code', {}); }
            catch (e) { return String(e.InnerException.TargetSite); }
            """, Failing());
        Assert.Equal(ScriptFailure.Failed, run.Failure?.Code);
        Assert.StartsWith("TypeError: ", run.Failure!.Message);
    }

    // The caller's cancellation cancels the host's task and still leaves RunAsync as a cancellation, also when the script catches the rejection
    // and returns.
    [Theory]
    [InlineData("try { await tools.call('search_code', {}); } catch { }\nreturn 'continued';")]
    [InlineData("try { await tools.call('search_code', {}); } catch { }\nwhile (true) { }")]
    [InlineData("await tools.call('search_code', {});")]
    public async Task The_callers_cancellation_propagates(string code)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var host = new Host(async _ =>
        {
            await Task.Delay(Timeout.Infinite, caller.Token);
            return Page;
        });
        caller.CancelAfter(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(code, host, caller.Token));
        Assert.Empty(host.Faults);
    }

    // A host call still pending at the wall time ends the script as timed out.
    [Fact]
    public async Task A_host_call_pending_at_the_wall_time_ends_as_timed_out()
    {
        var host = new Host(_ => new TaskCompletionSource<string>().Task);
        var run = await RunAsync("try { await tools.call('search_code', {}); } catch (e) { return e.message; }", host, wallTime: TimeSpan.FromSeconds(1));
        Assert.Equal((null, ScriptFailure.TimedOut), (run.Value, run.Failure?.Code));
    }

    // Arguments reach the host as JSON text; functions, promises and records inside them do not cross as objects.
    [Fact]
    public async Task Values_passed_inside_arrays_and_objects_reach_the_host_as_json_text()
    {
        var host = new Host();
        var run = await RunAsync("""
            const page = await tools.call('search_code', { query: 'q' });
            await tools.call('search_code', { types: [Object, Function, tools.call, page.hits[0]], nested: { f: files.read, p: Promise.resolve(1) } });
            await tools.call([Object], [page]).catch(() => {});
            try { await files.read({ path: [Function] }); } catch { }
            return 'done';
            """, host);
        Assert.Equal("done", run.Value);
        Assert.Equal([
            """search_code {"query":"q"}""",
            """search_code {"types":[null,null,null,{"ref":"ref:0","repository":"example.test/acme/api","path":"src/a.cs","excerpts":[{"startLine":3,"endLine":5,"text":"x","matchedLines":[4]}],"moreMatches":false}],"nested":{"p":{}}}""",
            """function Object() { [native code] } [{"status":"complete","causes":[],"ranked":true,"hits":[{"ref":"ref:0","repository":"example.test/acme/api","path":"src/a.cs","excerpts":[{"startLine":3,"endLine":5,"text":"x","matchedLines":[4]}],"moreMatches":false}]}]""",
            """files.read {"path":[null]}"""
        ], host.Arguments);
    }

    // Built-in string operations on a lone surrogate, the noncharacter U+FFFE or a leading combining dot return a value the script can use.
    [Theory]
    [InlineData("return '\\uD800'.normalize() === '\\uD800';")]
    [InlineData("return ['NFC', 'NFD', 'NFKC', 'NFKD'].every(x => 'a\\uDC00'.normalize(x) === 'a\\uDC00');")]
    [InlineData("return '\\uFFFE'.normalize() === '\\uFFFE';")]
    [InlineData("return '\\uD800'.localeCompare('\\uD800') === 0;")]
    [InlineData("return typeof new Intl.Collator('en').compare('\\uDC00', 'a') === 'number';")]
    [InlineData("return ['b', '\\uD800', 'a'].sort(new Intl.Collator('en').compare).length === 3;")]
    [InlineData("return '\\u0307'.toLocaleUpperCase('lt') === '\\u0307';")]
    public async Task String_built_ins_on_malformed_text_return_inside_the_script(string code)
    {
        var run = await RunAsync(code);
        Assert.Equal(("true", null), (run.Value, run.Failure?.Message));
    }
}
