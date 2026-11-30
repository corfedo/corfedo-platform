using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Corfedo.Channel.Web.Tests.Ai;

/// <summary>
/// The trace levels and Agent traces setting, run list, trace, trace node and administrator cancel routes of the Web API on the workspace host, with AI API in process or behind
/// its gRPC transport. The run is started at the operation level for the signed-in actor and stays queued.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TraceWebApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Trace_routes_return_the_callers_levels_runs_traces_and_nodes_and_change_the_setting()
    {
        await using var f = await AiWebFixture.CreateAsync(true);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var run = await f.StartRunAsync(session);
        BrowserTraceLevel[] own = [BrowserTraceLevel.Structure, BrowserTraceLevel.Content, BrowserTraceLevel.Costs];

        // The administrator holds Settings write, so the levels carry the setting with the installation's ceiling.
        using (var levels = await f.Get("/web-api/ai/traces/levels"))
        {
            Assert.Equal(HttpStatusCode.OK, levels.StatusCode);
            using var json = JsonDocument.Parse(await levels.Content.ReadAsStringAsync(Ct));
            Assert.Equal("""{"ownRuns":["structure","content","costs"],"everyRun":[]}""", json.RootElement.GetProperty("access").GetRawText());
            Assert.Equal("""{"ownRuns":["structure","content","costs"],"everyRun":[],"everyRunAvailable":["structure","content","costs"]}""",
                json.RootElement.GetProperty("setting").GetRawText());
            Assert.Equal("0", json.RootElement.GetProperty("revision").GetString());
        }

        var page = await ReadAsync<BrowserRunPage>(await f.Get("/web-api/ai/traces/runs"));
        var row = Assert.Single(page.Runs);
        Assert.Equal((run, "Where?", BrowserRunOrigin.Browser, BrowserTraceStatus.Queued), (row.RunId, row.ConversationTitle, row.Origin, row.Status));
        Assert.Equal((1, "Where?"), (row.Turn, row.Question));
        Assert.Equal(own, row.Levels);
        Assert.Equal(own, page.Access.OwnRuns);
        Assert.Equal([BrowserRunOrigin.Browser], page.Origins);
        Assert.Empty(page.Access.EveryRun);
        using (var all = await f.Get("/web-api/ai/traces/runs?scope=All")) Assert.Equal(HttpStatusCode.Forbidden, all.StatusCode);

        var trace = await ReadAsync<BrowserRunTrace>(await f.Get($"/web-api/ai/traces/runs/{run}"));
        Assert.Equal((run, true, BrowserTraceNodeKind.Run), (trace.Run.RunId, trace.Run.ConversationOwned, trace.Nodes[0].Kind));
        Assert.Equal((1, "Where?"), (trace.Run.Turn, trace.Run.Question));
        var node = await ReadAsync<BrowserTraceNodeDetail>(await f.Get($"/web-api/ai/traces/runs/{run}/node?id=run"));
        Assert.Equal("Where?", node.Inputs!.Message);
        using (var unknown = await f.Get($"/web-api/ai/traces/runs/{Guid.NewGuid()}")) Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var invalid = await f.Get($"/web-api/ai/traces/runs/{run}/node?id=call:x")) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var all = await f.Get($"/web-api/ai/traces/runs/{run}?scope=All")) Assert.Equal(HttpStatusCode.Forbidden, all.StatusCode);

        // The setting change needs the antiforgery token; the administrator then lists every run.
        var change = new BrowserAgentTracesChange { OwnRuns = own, EveryRun = [BrowserTraceLevel.Structure], ExpectedRevision = "0" };
        using (var forged = await f.Post("/web-api/ai/traces/levels", change)) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var changedSetting = await ReadAsync<BrowserAgentTracesChanged>(await f.Post("/web-api/ai/traces/levels", change, session.AntiforgeryToken));
        var setting = changedSetting.Setting;
        Assert.Equal("1", changedSetting.Revision);
        using (var stale = await f.Post("/web-api/ai/traces/levels", change, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal([BrowserTraceLevel.Structure], setting.EveryRun);
        Assert.Equal(own, setting.EveryRunAvailable);
        var changed = await ReadAsync<BrowserAgentTraceLevels>(await f.Get("/web-api/ai/traces/levels"));
        Assert.Equal([BrowserTraceLevel.Structure, BrowserTraceLevel.SystemPrompt], changed.Access.EveryRun);
        Assert.Equal(own, changed.Setting!.OwnRuns);
        Assert.Equal([BrowserTraceLevel.Structure], changed.Setting.EveryRun);
        Assert.Equal("1", changed.Revision);
        var every = await ReadAsync<BrowserRunPage>(await f.Get("/web-api/ai/traces/runs?scope=All"));
        Assert.Equal([BrowserTraceLevel.Structure, BrowserTraceLevel.SystemPrompt], every.Access.EveryRun);
        Assert.Equal(run, Assert.Single(every.Runs).RunId);
        // In the All scope the administrator's own run is read at the every-run levels, as any other run.
        var administrator = await ReadAsync<BrowserRunTrace>(await f.Get($"/web-api/ai/traces/runs/{run}?scope=All"));
        Assert.Equal([BrowserTraceLevel.Structure, BrowserTraceLevel.SystemPrompt], administrator.Levels);
        Assert.Null((await ReadAsync<BrowserTraceNodeDetail>(await f.Get($"/web-api/ai/traces/runs/{run}/node?id=run&scope=All"))).Inputs!.Message);

        // The administrator's cancel needs the antiforgery token, ends the run at once and names the administrator on the trace.
        using (var forged = await f.Post($"/web-api/ai/traces/runs/{run}/cancel", new { })) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var unknown = await f.Post($"/web-api/ai/traces/runs/{Guid.NewGuid()}/cancel", new { }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var cancelled = await ReadAsync<BrowserAgentRunCancellation>(await f.Post($"/web-api/ai/traces/runs/{run}/cancel", new { }, session.AntiforgeryToken));
        Assert.Equal(BrowserCancelAgentRunOutcome.Cancelled, cancelled.Outcome);
        var ended = (await ReadAsync<BrowserRunTrace>(await f.Get($"/web-api/ai/traces/runs/{run}?scope=All"))).Run;
        Assert.Equal((BrowserTraceStatus.Cancelled, (Guid?)session.ActorId, true), (ended.Status, ended.CancellationRequestedBy, ended.CancellationRequestedAt is not null));
        Assert.Equal(BrowserCancelAgentRunOutcome.AlreadyEnded,
            (await ReadAsync<BrowserAgentRunCancellation>(await f.Post($"/web-api/ai/traces/runs/{run}/cancel", new { }, session.AntiforgeryToken))).Outcome);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<T>(Json, Ct))!;
        }
    }
}
