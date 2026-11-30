using System.Text;
using System.Text.Json;
using Corfedo.Ai.Files;
using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Application.Search;
using Corfedo.Testing.Hosting.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Tests.Files;

/// <summary>
/// The files of a conversation through the agent's file tools and scripts: optimistic versions, repeats of an invocation, typed refusals,
/// citations, the tools a run is offered, the run context's file list, the files a subagent wrote and the artifacts runs return.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConversationFilesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every write is a new version based on the current one; a stale base, an existing path, an edit without its text or with several
    // matches, and an invalid path are refused with the codes the model acts on. An invocation that runs again gets its version back.
    [Fact]
    public async Task Writes_commit_new_versions_based_on_the_current_one()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel()
            .Call(("files_write", new() { ["path"] = "notes.md", ["content"] = "alpha\nbeta\n" }))
            .Call(("files_write", new() { ["path"] = "notes.md", ["content"] = "gamma\n", ["mode"] = "append", ["version"] = 1 }),
                ("files_write", new() { ["path"] = "notes.md", ["content"] = "again" }))
            .Call(("files_edit", new()
            {
                ["path"] = "notes.md", ["version"] = 2,
                ["edits"] = new[] { Replace("beta", "BETA"), Replace("a", "A", all: true) }
            }))
            .Call(("files_write", new() { ["path"] = "notes.md", ["content"] = "stale", ["version"] = 2 }),
                ("files_edit", new() { ["path"] = "notes.md", ["version"] = 3, ["edits"] = new[] { Replace("missing", "") } }))
            .Call(("files_edit", new() { ["path"] = "notes.md", ["version"] = 3, ["edits"] = new[] { Replace("A", "a") } }),
                ("files_read", new() { ["path"] = "notes.md", ["version"] = 1, ["start_line"] = 2 }),
                ("files_list", new()),
                ("files_write", new() { ["path"] = "../notes.md", ["content"] = "x" }))
            .Answer("Done.");
        using (var host = await ExecutionTestHost.StartAsync(fixture, model))
        {
            var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
            await ExecutionTestHost.UntilEndedAsync(fixture, started.RunId!.Value);
        }

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var versions = await db.WorkspaceFiles.OrderBy(x => x.Version).ToListAsync(Ct);
        Assert.Equal(["alpha\nbeta\n", "alpha\nbeta\ngamma\n", "AlphA\nBETA\ngAmmA\n"], versions.Select(x => Encoding.UTF8.GetString(x.Content)));
        Assert.All(versions, x => Assert.Equal(("notes.md", "text/markdown", 0), (x.Path, x.MediaType, x.WritePosition)));
        Assert.Equal([2, 3, 3], versions.Select(x => x.LineCount));
        var calls = await db.ToolInvocations.OrderBy(x => x.StepNumber).ThenBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.Equal([calls[0].ToolInvocationId, calls[1].ToolInvocationId, calls[3].ToolInvocationId], versions.Select(x => x.ToolInvocationId!.Value));

        var results = await Results(db, calls);
        Assert.Equal("wrote notes.md version 1 (2 lines, 11 B)\n", results[0]);
        // The append runs beside it, so the current version it names is 1 or 2.
        Assert.Equal("stale_version", Failure(results[2]).Code);
        Assert.Equal("wrote notes.md version 3 (3 lines, 17 B)\n5 replacements\n", results[3]);
        Assert.Equal(("stale_version", 3), Failure(results[4]));
        Assert.Equal(("edit_not_found", null), Failure(results[5]));
        Assert.Equal(("edit_ambiguous", null), Failure(results[6]));
        Assert.Equal("notes.md version 1 (text/markdown, lines 2-2 of 2)\n2\tbeta\n", results[7]);
        Assert.Matches(@"^1 file\nnotes\.md\tv3\ttext/markdown\t3 lines\t17 B\t\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ\n$", results[8]);
        Assert.Equal(("invalid_argument", null), Failure(results[9]));

        // The first call, run again, gets its version back instead of writing another.
        var again = await ConversationFiles.WriteAsync(db, new()
        {
            TenantId = fixture.Tenant, RunId = calls[0].RunId, ToolInvocationId = calls[0].ToolInvocationId, Position = 0, Path = "notes.md", Content = "other"
        }, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(("notes.md", 1, 2), (again!.Written!.Path, again.Written.Version, again.Written.LineCount));
        Assert.Equal(3, await db.WorkspaceFiles.CountAsync(Ct));
    }

    // A conversation with files offers files_list and files_read to a profile without the files switch, and its run context lists them; the
    // system prompt says which files the agent writes only with the switch.
    [Fact]
    public async Task A_conversation_with_files_offers_their_read_tools_and_lists_them()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var writer = await AiTestData.SeedAsync(fixture, tools: ["files"]);
        var reader = await AiTestData.SeedAsync(fixture, name: "Reader", tools: ["delegate"]);
        var model = new ScriptedModel()
            .Call(("files_write", new() { ["path"] = "data/deps.csv", ["content"] = "name,version\nnpgsql,9\n" }))
            .Answer("Written.")
            .Answer("Read.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var first = await ExecutionTestHost.StartRunAsync(host, fixture, writer.Profile);
        await ExecutionTestHost.UntilEndedAsync(fixture, first.RunId!.Value);
        var second = await ExecutionTestHost.StartRunAsync(host, fixture, reader.Profile, conversation: first.ConversationId);
        await ExecutionTestHost.UntilEndedAsync(fixture, second.RunId!.Value);

        Assert.Equal(["files_list", "files_read", "files_write", "files_edit", "return_artifact"], Tools(model.Requests[0]));
        Assert.Contains("write the files of this conversation", System(model.Requests[0]));
        Assert.Equal(["files_list", "files_read", "delegate"], Tools(model.Requests[2]));
        Assert.Contains("You cannot write files in this conversation.", System(model.Requests[2]));
        Assert.Contains("you cannot change code, repositories or any other state", System(model.Requests[2]));
        var note = model.Requests[2].Messages.SelectMany(x => x.Contents).OfType<TextContent>().Select(x => x.Text)
            .Last(x => x.StartsWith(RunContextNote.Element, StringComparison.Ordinal));
        Assert.Contains("<files>\n<file version=\"1\" lines=\"2\">data/deps.csv</file>\n</files>", note);
    }

    // A file written directly cites evidence of the conversation with cite: links; keys naming none go back to the writer. A script's refs in
    // written text become citation keys, its items are evidence of the run_script call, and a stale write rejects with the current version.
    [Fact]
    public async Task File_versions_cite_the_conversations_evidence_also_when_a_script_writes_them()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var name = await f.RepositoryNameAsync();
        var model = new ScriptedModel()
            .Call((CoreTools.ReadFile, new() { ["repository"] = name, ["path"] = "src/code.cs" }))
            .Call(("files_write", new() { ["path"] = "report.md", ["content"] = "See [code](cite:c1:1-1) and [gone](cite:c9).\n" }))
            .Call((CoreTools.RunScript, new() { ["code"] = """
                const page = await tools.call('search_code', { query: '"needle"' });
                const lines = page.hits.slice(0, 1).map(hit => `- [${hit.path}](cite:${hit.ref})`).join('\n');
                const written = await files.write({ path: 'hits.md', content: lines + '\n' });
                const read = await files.read({ path: 'report.md' });
                let stale = null;
                try { await files.write({ path: 'hits.md', content: 'x', version: 7 }); } catch (e) { stale = `${e.code} ${e.currentVersion}`; }
                return { version: written.version, lines: written.lines, report: read.lineCount, stale };
                """ }))
            .Answer("Done.");
        var identity = f.Serving.Forge.Identity;
        var seeded = await AiTestData.SeedAsync(identity);
        var tools = new ScriptRouting(new LocalGateway(f.Serving.Forge.GatewayDestination, Workloads.Caller(PlatformRole.AiExecutor)!));
        using (var host = await ExecutionTestHost.StartAsync(identity, model, gateway: tools,
                   scripts: new LocalGateway(f.Serving.Forge.GatewayDestination, Workloads.Caller(PlatformRole.AiScripts)!)))
        {
            tools.Scripts = new LocalGateway(host.Services.GetRequiredService<OperationInvoker>(), Workloads.Caller(PlatformRole.AiExecutor)!);
            var started = await ExecutionTestHost.StartRunAsync(host, identity, seeded.Profile);
            await ExecutionTestHost.UntilEndedAsync(identity, started.RunId!.Value);
        }

        await using var db = identity.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var calls = await db.ToolInvocations.OrderBy(x => x.StepNumber).ToListAsync(Ct);
        var results = await Results(db, calls);
        Assert.Equal("wrote report.md version 1 (1 line, 45 B)\nthese cite: keys name no evidence of this conversation; fix them with files_edit: c9\n",
            results[1]);
        Assert.StartsWith("{\"version\":1,\"lines\":1,\"report\":1,\"stale\":\"stale_version 1\"}\n", results[2]);

        var hits = await db.WorkspaceFiles.SingleAsync(x => x.Path == "hits.md", Ct);
        Assert.Equal("- [src/code.cs](cite:c1)\n", Encoding.UTF8.GetString(hits.Content));
        Assert.Equal((calls[2].ToolInvocationId, 0), (hits.ToolInvocationId!.Value, hits.WritePosition!.Value));
        var citations = await db.FileCitations.OrderBy(x => x.Path).ThenBy(x => x.Number).ToListAsync(Ct);
        Assert.Equal([("hits.md", 1, (int?)null), ("report.md", 1, 1)], citations.Select(x => (x.Path, x.Ordinal, x.StartLine)));
        // The script's evidence is the item it wrote into a file; its result returned none.
        var occurrence = await db.EvidenceOccurrences.SingleAsync(x => x.ToolInvocationId == calls[2].ToolInvocationId, Ct);
        Assert.Equal(1, occurrence.Ordinal);
        Assert.Equal(1, await db.ConversationEvidence.CountAsync(Ct));
    }

    // A delegate result ends with the files the subagent wrote, by path and version.
    [Fact]
    public async Task A_delegate_result_lists_the_files_the_subagent_wrote()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Write the notes.";
        var model = new ScriptedModel()
            .Call((CoreTools.Delegate, new() { ["task"] = task }))
            .Answer("The subagent wrote them.")
            .Route(task, new ScriptedModel()
                .Call(("files_write", new() { ["path"] = "notes.md", ["content"] = "one\n" }))
                .Call(("files_write", new() { ["path"] = "notes.md", ["content"] = "two\n", ["version"] = 1 }),
                    ("files_write", new() { ["path"] = "data/a.csv", ["content"] = "a\n" }))
                .Answer("Written."));
        using (var host = await ExecutionTestHost.StartAsync(fixture, model))
        {
            var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
            await ExecutionTestHost.UntilEndedAsync(fixture, started.RunId!.Value);
        }

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var delegated = await db.ToolInvocations.SingleAsync(x => x.Name == CoreTools.Delegate, Ct);
        var result = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == delegated.ToolInvocationId, Ct);
        using var json = JsonDocument.Parse(result.Content);
        Assert.Equal("data/a.csv v1, notes.md v2", json.RootElement.GetProperty("files_written").GetString());
    }

    // Each run returns its own artifacts, which point at file versions: the current one by default, a run returns a version once, and an
    // invocation that runs again gets its artifact back. A later run that returns the edited file creates a new artifact and the earlier one
    // keeps its version. A missing file, a script and a subagent are refused.
    [Fact]
    public async Task Each_run_returns_its_own_artifacts_of_file_versions()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Return the report.";
        var model = new ScriptedModel()
            .Call(("files_write", new() { ["path"] = "out/report.md", ["content"] = "# Report\n" }))
            .Call(("return_artifact", new() { ["path"] = "out/report.md", ["format"] = "original", ["name"] = "Dependency report" }))
            .Call(("return_artifact", new() { ["path"] = "out/report.md", ["version"] = 1, ["format"] = "original" }),
                ("return_artifact", new() { ["path"] = "missing.md", ["format"] = "original" }),
                (CoreTools.Delegate, new() { ["task"] = task }))
            .Answer("Here is the report.")
            .Call(("files_edit", new() { ["path"] = "out/report.md", ["version"] = 1, ["edits"] = new[] { Replace("Report", "Report v2") } }))
            .Call(("return_artifact", new() { ["path"] = "out/report.md", ["format"] = "original" }))
            .Answer("Updated.")
            .Route(task, new ScriptedModel()
                .Call(("return_artifact", new() { ["path"] = "out/report.md", ["format"] = "original" }))
                .Answer("Refused."));
        Guid first, second;
        using (var host = await ExecutionTestHost.StartAsync(fixture, model))
        {
            var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
            first = started.RunId!.Value;
            await ExecutionTestHost.UntilEndedAsync(fixture, first);
            second = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, conversation: started.ConversationId)).RunId!.Value;
            await ExecutionTestHost.UntilEndedAsync(fixture, second);
        }

        await using var db = fixture.TenantDb();
        Assert.All(await db.AgentRuns.ToListAsync(Ct), x => Assert.Equal(AgentRunOutcome.Completed, x.Outcome));
        var calls = await db.ToolInvocations.Where(x => x.Name == "return_artifact").OrderBy(x => x.RunId == second).ThenBy(x => x.ParentInvocationId != null)
            .ThenBy(x => x.StepNumber)
            .ThenBy(x => x.Ordinal).ToListAsync(Ct);
        var results = await Results(db, calls);
        Assert.Equal("returned out/report.md version 1 as the artifact Dependency report (text/markdown)\n", results[0]);
        // The same version again names the run's artifact.
        Assert.Equal(results[0], results[1]);
        Assert.Equal(("file_not_found", null), Failure(results[2]));
        var subagent = calls.Single(x => x.ParentInvocationId is not null);
        Assert.Equal(("invalid_argument", null), Failure(results[calls.IndexOf(subagent)]));
        Assert.Equal("returned out/report.md version 2 as the artifact report.md (text/markdown)\n", results[^1]);

        var artifacts = await ConversationArtifacts.ReadAsync(db, [first, second], Ct);
        Assert.Equal([("Dependency report", "out/report.md", 1)], artifacts[first].Select(x => (x.Name, x.Path, x.Version)));
        Assert.Equal([("report.md", "out/report.md", 2)], artifacts[second].Select(x => (x.Name, x.Path, x.Version)));

        // The first call, run again, gets its artifact back.
        var again = await ConversationArtifacts.ReturnAsync(db, new()
        {
            TenantId = fixture.Tenant, RunId = first, ToolInvocationId = calls[0].ToolInvocationId, Path = "other.md", Format = ArtifactFormat.Original
        }, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(artifacts[first].Single().ArtifactId, again!.Returned!.ArtifactId);
        Assert.Equal(2, await db.AgentArtifacts.CountAsync(Ct));
    }

    private static Dictionary<string, object?> Replace(string old, string replacement, bool all = false) =>
        all ? new() { ["old"] = old, ["new"] = replacement, ["replace_all"] = true } : new() { ["old"] = old, ["new"] = replacement };

    private static async Task<string[]> Results(CorfedoDbContext db, IReadOnlyList<ToolInvocation> calls)
    {
        // A later run's transcript repeats earlier results; each call's result is the one in the transcript of the instance that made it.
        var results = await db.AgentTranscript.OfType<TranscriptToolResult>().ToListAsync(Ct);
        return [.. calls.Select(x => results.Single(r => r.ToolInvocationId == x.ToolInvocationId && r.AgentInstanceId == x.AgentInstanceId).Content)];
    }

    private static (string Code, int? Current) Failure(string result)
    {
        using var json = JsonDocument.Parse(result);
        return (json.RootElement.GetProperty("code").GetString()!,
            json.RootElement.TryGetProperty("current_version", out var current) ? current.GetInt32() : null);
    }

    private static string[] Tools(ScriptedModel.ScriptedRequest request) => [.. request.Options.Tools!.Select(x => x.Name)];

    private static string System(ScriptedModel.ScriptedRequest request) =>
        string.Concat(request.Messages.Where(x => x.Role == ChatRole.System).Select(x => x.Text));

    /// <summary>The AI executor's Gateway client: script calls to the script role of the run's host, tool calls to the fixture's Gateway.</summary>
    private sealed class ScriptRouting(IGateway tools) : IGateway
    {
        public IGateway? Scripts { get; set; }

        public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            (operation is RunAgentScriptRequest ? Scripts! : tools).InvokeAsync(operation, authority, cancellationToken);

        public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            tools.StreamAsync(operation, authority, cancellationToken);
    }
}
