using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Tools;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Application.Search;
using Corfedo.Testing.Hosting.Sources;
using Corfedo.Testing.Hosting.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Tests.Execution.Tools;

/// <summary>Code tools of a run over a served repository: Gateway reads, compact results with citation keys, evidence and typed failures.</summary>
[Trait("Category", "Integration")]
public sealed class AgentToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_file_returned_by_search_and_read_has_one_key_and_the_answer_resolves_its_citations()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var repository = f.Serving.RepositoryId;
        var name = await f.RepositoryNameAsync();
        var model = new ScriptedModel()
            .Call((CoreTools.SearchCode, new() { ["query"] = "\"needle\"" }))
            .Call((CoreTools.ReadFile, new() { ["repository"] = name, ["path"] = "src/code.cs" }))
            .Answer("Built in [code](cite:c1), here [line](cite:c1:1-1), past [end](cite:c1:1-99999), beyond [file](cite:c1:99998-99999), reversed [r](cite:c1:2-1), not in [x](cite:c9).");
        var run = await RunAsync(f, model);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var invocations = await db.ToolInvocations.OrderBy(x => x.StepNumber).ThenBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.All(invocations, x => Assert.Equal((ToolInvocationState.Completed, (string?)null), (x.State, x.ErrorCode)));
        var revision = (await f.PrepareAsync()).Repositories.Single().Revision!;
        var evidence = await db.ConversationEvidence.SingleAsync(Ct);
        Assert.Equal((1, EvidenceKind.Source, repository, revision, "src/code.cs"), (evidence.Ordinal, evidence.Kind, evidence.RepositoryId, evidence.Revision, evidence.Path));
        Assert.True(evidence.LineCount > 0);
        var occurrences = await db.EvidenceOccurrences.ToListAsync(Ct);
        Assert.Equal(invocations.Select(x => x.ToolInvocationId).Order(), occurrences.Select(x => x.ToolInvocationId).Order());
        Assert.All(occurrences, x => Assert.Equal((run, 1, 0), (x.RunId, x.Ordinal, x.Rank)));
        Assert.NotEmpty(occurrences.Single(x => x.ToolInvocationId == invocations[1].ToolInvocationId).Lines);
        var citations = await db.EvidenceCitations.OrderBy(x => x.Number).ToListAsync(Ct);
        // A range ending past the file ends at its last line; one starting beyond the file cites the file without lines.
        Assert.Equal([(1, (int?)null, (int?)null), (1, 1, 1), (1, 1, evidence.LineCount), (1, null, null)],
            citations.Select(x => (x.Ordinal, x.StartLine, x.EndLine)));

        // Results carry each item's citation key, canonical repository name and short revision, never the repository ID.
        var results = await db.AgentTranscript.OfType<TranscriptToolResult>().ToDictionaryAsync(x => x.ToolInvocationId, Ct);
        var search = results[invocations[0].ToolInvocationId].Content;
        Assert.StartsWith($"status: complete\n## {name} revision {revision[..12]}\n[c1] src/code.cs\n", search);
        Assert.DoesNotContain("repository_id", search);
        Assert.StartsWith($"## {name} revision {revision[..12]}\n[c1] src/code.cs (", results[invocations[1].ToolInvocationId].Content);

        var events = await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct);
        // Each completed call streams its items: key, thing with the canonical repository name, and the lines its result showed.
        var completed = events.OfType<ToolCompletedEvent>().ToArray();
        Assert.All(completed, x => Assert.Equal(("c1", EvidenceKind.Source, repository, name, revision, "src/code.cs"),
            (x.Evidence.Single().Key, x.Evidence.Single().Kind, x.Evidence.Single().RepositoryId, x.Evidence.Single().RepositoryName, x.Evidence.Single().Revision,
                x.Evidence.Single().Path)));
        Assert.Equal(occurrences.Single(x => x.ToolInvocationId == invocations[1].ToolInvocationId).Lines.Select(x => (x.Start, x.End)),
            completed[1].Evidence.Single().Lines.Select(x => (x.Start, x.End)));
        // The stored payload, which the browser stream passes through, names the kind in snake case and the repository ID as a string.
        using (var json = JsonDocument.Parse(AgentEventPayloads.Serialize(completed[0])))
        {
            var entry = Assert.Single(json.RootElement.GetProperty("evidence").EnumerateArray());
            Assert.Equal(("source", repository.ToString(CultureInfo.InvariantCulture)), (entry.GetProperty("kind").GetString(), entry.GetProperty("repositoryId").GetString()));
        }
        Assert.Equal(["c1:2-1", "c9"], Assert.IsType<RunCompletedEvent>(events[^1]).UnresolvedCitations);
    }

    // A script's result carries the citation keys of the items whose refs it returned; the items it only read are not evidence.
    [Fact]
    public async Task A_script_returns_citation_keys_for_the_items_it_returned()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var repository = f.Serving.RepositoryId;
        var model = new ScriptedModel()
            .Call((CoreTools.RunScript, new() { ["code"] = """
                const page = await tools.call('search_code', { query: '"needle"' });
                console.log(`${page.hits.length} hits`);
                return page.hits.slice(0, 1).map(hit => `{ref:0} ${hit.ref} ${hit.path}`).join('\n');
                """ }))
            .Answer("Built in [code](cite:c1).");
        var run = await RunAsync(f, model, scripts: true);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var invocation = await db.ToolInvocations.SingleAsync(Ct);
        Assert.Equal((CoreTools.RunScript, ToolInvocationState.Completed, (string?)null, 1), (invocation.Name, invocation.State, invocation.ErrorCode, invocation.ResultCount));
        var result = Assert.Single(await Results(db));
        Assert.Matches(@"^\{ref:0} c1 src/code\.cs\nconsole:\n\d+ hits\ncalls: search_code 1 in \d+\.\d s\n$", result);
        var evidence = await db.ConversationEvidence.SingleAsync(Ct);
        Assert.Equal((1, EvidenceKind.Source, repository, "src/code.cs"), (evidence.Ordinal, evidence.Kind, evidence.RepositoryId, evidence.Path));
        var occurrence = await db.EvidenceOccurrences.SingleAsync(Ct);
        Assert.Equal((run, invocation.ToolInvocationId, 1), (occurrence.RunId, occurrence.ToolInvocationId, occurrence.Ordinal));
        var citation = await db.EvidenceCitations.SingleAsync(Ct);
        Assert.Equal((1, (int?)null), (citation.Ordinal, citation.StartLine));
        var completed = (await db.AgentStreamEvents.Select(x => x.Payload).ToListAsync(Ct)).OfType<ToolCompletedEvent>().Single();
        Assert.Equal(("c1", "src/code.cs"), (completed.Evidence.Single().Key, completed.Evidence.Single().Path));
        Assert.Equal(1, await db.AgentRuns.Select(x => x.ScriptCallsUsed).SingleAsync(Ct));
    }

    [Fact]
    public async Task Lines_on_a_directory_key_are_dropped_from_its_citation()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var model = new ScriptedModel()
            .Call((CoreTools.ListTree, new() { ["repository"] = await f.RepositoryNameAsync(), ["directory"] = "src" }))
            .Answer("Listed in [src](cite:c1:2-4).");
        await RunAsync(f, model);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        Assert.Equal(EvidenceKind.Directory, (await db.ConversationEvidence.SingleAsync(Ct)).Kind);
        var citation = await db.EvidenceCitations.SingleAsync(Ct);
        Assert.Equal((1, (int?)null, (int?)null), (citation.Ordinal, citation.StartLine, citation.EndLine));
        var events = await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct);
        Assert.Empty(Assert.IsType<RunCompletedEvent>(events[^1]).UnresolvedCitations);
    }

    [Fact]
    public async Task Parallel_calls_returning_one_file_share_its_key()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var repository = await f.RepositoryNameAsync();
        var model = new ScriptedModel()
            .Call((CoreTools.ReadFile, new() { ["repository"] = repository, ["path"] = "src/code.cs" }),
                (CoreTools.SearchCode, new() { ["query"] = "\"needle\"" }),
                (CoreTools.ReadFile, new() { ["repository"] = repository, ["path"] = "src/code.cs", ["start_line"] = 1, ["end_line"] = 1 }))
            .Answer("Done.");
        await RunAsync(f, model);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        Assert.Equal(1, (await db.ConversationEvidence.SingleAsync(Ct)).Ordinal);
        Assert.Equal([1, 1, 1], await db.EvidenceOccurrences.Select(x => x.Ordinal).ToListAsync(Ct));
        Assert.Equal(1, (await db.Conversations.SingleAsync(Ct)).LastEvidenceOrdinal);
    }

    [Fact]
    public async Task A_stale_revision_and_invalid_arguments_are_typed_results()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var repository = await f.RepositoryNameAsync();
        var model = new ScriptedModel()
            .Call((CoreTools.ReadFile, new() { ["repository"] = repository, ["path"] = "src/code.cs", ["revision"] = new string('f', 40) }),
                (CoreTools.SearchCode, new() { ["limit"] = 5 }),
                (CoreTools.ReadFile, new() { ["repository"] = repository, ["path"] = "src/code.cs", ["start_line"] = 5, ["end_line"] = 2 }),
                (CoreTools.SearchCode, new() { ["query"] = "\"needle\"", ["limit"] = 50 }))
            .Answer("Nothing to cite.");
        await RunAsync(f, model);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        var invocations = await db.ToolInvocations.OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.Equal([ToolOutcome.StaleRevision, "invalid_argument", "invalid_argument", "invalid_argument"], invocations.Select(x => x.ErrorCode));
        Assert.Empty(await db.EvidenceOccurrences.ToListAsync(Ct));
        var stale = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == invocations[0].ToolInvocationId, Ct);
        using var content = JsonDocument.Parse(stale.Content);
        Assert.Equal((ToolOutcome.StaleRevision, false, (await f.PrepareAsync()).Repositories.Single().Revision![..12]),
            (content.RootElement.GetProperty("code").GetString(), content.RootElement.GetProperty("retryable").GetBoolean(),
                content.RootElement.GetProperty("current_revision").GetString()));
        Assert.True(stale.IsError);
        // Argument messages name the tool's parameters, not the C# properties.
        var limit = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == invocations[3].ToolInvocationId, Ct);
        using var limitContent = JsonDocument.Parse(limit.Content);
        Assert.Contains("field limit", limitContent.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Tree_pages_hold_the_limit_or_100_entries_and_code_text_reaches_the_model_unescaped()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        const string code = "List<int> a = b && c; // 'é'\n";
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(EngineReadResponses.Found(request, code));
        var repository = await f.RepositoryNameAsync();
        var model = new ScriptedModel()
            .Call((CoreTools.ListTree, new() { ["repository"] = repository, ["directory"] = "src" }),
                (CoreTools.ReadFile, new() { ["repository"] = repository, ["path"] = "src/code.cs" }),
                (CoreTools.ListTree, new() { ["repository"] = repository, ["limit"] = 5 }))
            .Answer("Done.");
        await RunAsync(f, model);

        Assert.Equal([5u, 100u], f.First.TreeRequests.Concat(f.Second.TreeRequests).Select(x => x.PageSize).Order());
        await using var db = f.Serving.Forge.Identity.TenantDb();
        // The root lists its entries by their own names.
        var trees = await db.ToolInvocations.Where(x => x.Name == CoreTools.ListTree).OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.All(trees, x => Assert.Null(x.ErrorCode));
        var revision = (await f.PrepareAsync()).Repositories.Single().Revision![..12];
        var listed = new List<string>();
        foreach (var tree in trees)
            listed.Add((await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == tree.ToolInvocationId, Ct)).Content);
        // Parallel calls receive their keys in completion order, and continuations are sealed tokens.
        Assert.Equal([
            $"## {repository} revision {revision}\n[cN] src/ (2 entries on this page, more follow)\nmodule/\nz.cs\t10 B\ncontinuation: …\n",
            $"## {repository} revision {revision}\n[cN] / (2 entries on this page, more follow)\nmodule/\nz.cs\t10 B\ncontinuation: …\n"],
            listed.Select(x => Regex.Replace(Regex.Replace(x, @"\[c\d+\]", "[cN]"), "continuation: .+\n", "continuation: …\n")));
        var read = await db.ToolInvocations.SingleAsync(x => x.Name == CoreTools.ReadFile, Ct);
        var result = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == read.ToolInvocationId, Ct);
        Assert.Contains("List<int> a = b && c; // 'é'", result.Content);
    }

    // A subagent's read is attributed to the run and the child's own invocation, whose parent is the delegate call.
    [Fact]
    public async Task A_subagent_read_carries_the_run_and_its_own_invocation_under_the_delegate_call()
    {
        var capture = ReadEventsCapture.Capture();
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, capture);
        f.AnswerReads();
        const string task = "Find the needle.";
        var child = new ScriptedModel().Call((CoreTools.SearchCode, new() { ["query"] = "\"needle\"" })).Answer("In src/code.cs.");
        var model = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = task })).Answer("Done.").Route(task, child);
        var run = await RunAsync(f, model);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var delegated = await db.ToolInvocations.SingleAsync(x => x.Name == CoreTools.Delegate, Ct);
        var search = await db.ToolInvocations.SingleAsync(x => x.Name == CoreTools.SearchCode, Ct);
        var instance = await db.AgentInstances.SingleAsync(x => x.ParentInvocationId == delegated.ToolInvocationId, Ct);
        Assert.Equal((instance.AgentInstanceId, (Guid?)delegated.ToolInvocationId), (search.AgentInstanceId, search.ParentInvocationId));
        var read = Assert.Single(capture.Messages);
        Assert.Equal((run, search.ToolInvocationId, InvocationChannel.Ai, InvocationPerformerKind.Agent),
            (read.Provenance.RunId, read.Provenance.ToolInvocationId, read.Provenance.Channel, read.Provenance.PerformerKind));
    }

    [Fact]
    public async Task Every_accepted_name_form_reads_the_same_repository()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var canonical = await f.RepositoryNameAsync();
        var ownerAndName = canonical[(canonical.IndexOf('/') + 1)..];
        var name = canonical[(canonical.LastIndexOf('/') + 1)..];
        string[] forms = ["https://" + canonical, canonical, ownerAndName, name, "https://" + canonical.ToUpperInvariant() + ".git/"];
        var model = new ScriptedModel()
            .Call([.. forms.Select(form => (CoreTools.ReadFile, new Dictionary<string, object?> { ["repository"] = form, ["path"] = "src/code.cs" })),
                (CoreTools.SearchCode, new() { ["query"] = "\"needle\"", ["repositories"] = new[] { name, canonical } })])
            .Answer("In [code](cite:c1).");
        await RunAsync(f, model);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        var invocations = await db.ToolInvocations.OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.All(invocations, x => Assert.Null(x.ErrorCode));
        Assert.Equal(Enumerable.Repeat(1, forms.Length + 1), await db.EvidenceOccurrences.OrderBy(x => x.Ordinal).Select(x => x.Ordinal).ToListAsync(Ct));
        Assert.Equal(f.Serving.RepositoryId, (await db.ConversationEvidence.SingleAsync(Ct)).RepositoryId);
    }

    // The served repository indexes HEAD and shows its serving build's short revision and commit date; the other one has no serving build and shows none.
    [Fact]
    public async Task List_repositories_lists_and_searches_readable_repositories_by_canonical_name()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var served = await f.RepositoryNameAsync();
        var other = await DiscoverAsync(f, 43, "other/tools");
        var model = new ScriptedModel()
            .Call((CoreTools.ListRepositories, new()), (CoreTools.ListRepositories, new() { ["query"] = "TOOLS" }))
            .Answer("Two repositories.");
        await RunAsync(f, model);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        var results = await Results(db);
        Assert.Equal([[served, other], [other]], results.Select(Repositories));
        var serving = await (from publication in db.RepositoryPublications
                             join build in db.IndexBuilds on publication.ServingBuildId equals build.BuildId
                             where publication.RepositoryId == f.Serving.RepositoryId
                             select new { build.PinnedCommit, build.CommittedAt }).SingleAsync(Ct);
        Assert.Equal($"2 repositories\n{served} HEAD revision {serving.PinnedCommit[..12]} committed {serving.CommittedAt!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)}\n{other} not indexed\n", results[0]);
        Assert.Empty(await db.ConversationEvidence.ToListAsync(Ct));
    }

    [Fact]
    public async Task An_ambiguous_short_name_fails_with_its_candidates()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var served = await f.RepositoryNameAsync();
        var name = served[(served.LastIndexOf('/') + 1)..];
        var namesake = await DiscoverAsync(f, 43, "other/" + name);
        var model = new ScriptedModel()
            .Call((CoreTools.ReadFile, new() { ["repository"] = name, ["path"] = "src/code.cs" }), (CoreTools.ReadFile, new() { ["repository"] = served, ["path"] = "src/code.cs" }))
            .Answer("Ambiguous.");
        await RunAsync(f, model);

        await using var db = f.Serving.Forge.Identity.TenantDb();
        var results = await Results(db);
        using var failure = JsonDocument.Parse(results[0]);
        Assert.Equal("ambiguous_repository", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal($"Several repositories are named {name}; use one of: {served}, {namesake}.", failure.RootElement.GetProperty("message").GetString());
        Assert.StartsWith($"## {served} ", results[1]);
    }

    // Within the selected sources a repository outside them is unknown, its short name is unique and the listing shows only the selection;
    // a search reports a name outside them.
    [Fact]
    public async Task Selected_sources_limit_the_listing_and_the_names_a_run_can_read()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var served = await f.RepositoryNameAsync();
        var name = served[(served.LastIndexOf('/') + 1)..];
        var namesake = await DiscoverAsync(f, 43, "other/" + name);
        var model = new ScriptedModel()
            .Call((CoreTools.ReadFile, new() { ["repository"] = namesake, ["path"] = "src/code.cs" }),
                (CoreTools.ReadFile, new() { ["repository"] = "corfedo/missing", ["path"] = "src/code.cs" }),
                (CoreTools.ReadFile, new() { ["repository"] = name, ["path"] = "src/code.cs" }), (CoreTools.ListRepositories, new()))
            .Call((CoreTools.SearchCode, new() { ["query"] = "\"needle\"", ["repositories"] = new[] { "corfedo/missing", name } }))
            .Answer("Selected.");
        var run = await RunAsync(f, model, new() { Mode = AiSourceMode.Only, RepositoryIds = [f.Serving.RepositoryId] });
        await using (var db = f.Serving.Forge.Identity.TenantDb())
        {
            var invocations = await db.ToolInvocations.Where(x => x.RunId == run).OrderBy(x => x.StepNumber).ThenBy(x => x.Ordinal).ToListAsync(Ct);
            Assert.Equal(["not_found", "not_found", null, null, null], invocations.Select(x => x.ErrorCode));
            var results = await Results(db, run);
            Assert.StartsWith($"## {served} ", results[2]);
            Assert.Equal($"No repository of this run is named {namesake}. Similar names: {served}.", Message(results[0]));
            Assert.Equal("No repository of this run is named corfedo/missing. Use list_repositories to find its name.", Message(results[1]));
            Assert.Equal([served], Repositories(results[3]));
            // A search names the requested names that match no repository of the run and searches the others.
            Assert.Contains("no repository you can read is named corfedo/missing; use list_repositories to find its name", results[4]);
            var note = await db.AgentTranscript.OfType<TranscriptRuntimeNote>().SingleAsync(x => x.RunId == run, Ct);
            Assert.Contains($"<repository>{served}</repository>", note.Text);
        }
    }

    // Discovers a forge repository beside the served one without building it; returns its canonical name.
    private static async Task<string> DiscoverAsync(SearchWorld.CallFixture f, long id, string name)
    {
        var forge = f.Serving.Forge;
        forge.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(id, name)], HasMore = false };
        await using var db = forge.Identity.TenantDb();
        var rule = await db.DiscoveryRules.SingleAsync(Ct);
        await forge.DiscoverAsync(rule);
        await forge.WaitForReadStateAsync();
        var repository = await db.Repositories.SingleAsync(x => x.ExternalRepositoryId == id.ToString(CultureInfo.InvariantCulture), Ct);
        return CodeRepositoryName.Canonical(repository.ForgeOrigin, repository.CurrentName);
    }

    // The results of a run's tool calls, or of every run's, in call order.
    private static async Task<string[]> Results(Corfedo.Data.Context.CorfedoDbContext db, Guid? run = null)
    {
        var calls = await db.ToolInvocations.Where(x => run == null || x.RunId == run).OrderBy(x => x.StepNumber).ThenBy(x => x.Ordinal)
            .Select(x => x.ToolInvocationId).ToListAsync(Ct);
        var results = await db.AgentTranscript.OfType<TranscriptToolResult>().Where(x => calls.Contains(x.ToolInvocationId)).ToDictionaryAsync(x => x.ToolInvocationId, Ct);
        return [.. calls.Select(x => results[x].Content)];
    }

    // The names of a repository listing, after its count line.
    private static string[] Repositories(string result) => [.. result.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(x => x.Split(' ')[0])];

    private static string Message(string failure)
    {
        using var document = JsonDocument.Parse(failure);
        return document.RootElement.GetProperty("message").GetString()!;
    }

    // Runs one script to completion with the AI executor's tool calls sent to the fixture's Gateway; returns the run. With scripts, run_script
    // calls go to the host's script role, whose calls go to the fixture's Gateway.
    private static async Task<Guid> RunAsync(SearchWorld.CallFixture f, ScriptedModel model, AiSourceRestriction? sources = null, bool scripts = false)
    {
        var identity = f.Serving.Forge.Identity;
        var seeded = await AiTestData.SeedAsync(identity);
        var tools = new ScriptRouting(new LocalGateway(f.Serving.Forge.GatewayDestination, Workloads.Caller(PlatformRole.AiExecutor)!));
        using var host = await ExecutionTestHost.StartAsync(identity, model, gateway: tools,
            scripts: scripts ? new LocalGateway(f.Serving.Forge.GatewayDestination, Workloads.Caller(PlatformRole.AiScripts)!) : null);
        tools.Scripts = new LocalGateway(host.Services.GetRequiredService<OperationInvoker>(), Workloads.Caller(PlatformRole.AiExecutor)!);
        var started = await ExecutionTestHost.StartRunAsync(host, identity, seeded.Profile, sources: sources);
        await ExecutionTestHost.UntilEndedAsync(identity, started.RunId!.Value);
        return started.RunId.Value;
    }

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
