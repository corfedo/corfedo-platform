using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Web.Tests.Ai;

/// <summary>
/// The run watch, cancellation and client tool result routes of the Web API on the workspace host, with AI API in process or behind its
/// gRPC transport. Runs are started at the operation level for the signed-in actor; an executor process runs them where a test starts one.
/// </summary>
[Trait("Category", "Integration")]
// Each test takes a workspace of its own on hosts the class shares; the test that starts an AI executor creates dedicated hosts.
public sealed class AiWebApiTests(AiWebHosts hosts) : IClassFixture<AiWebHosts>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_watch_streams_server_sent_events_until_the_cancel_route_ends_the_run()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var run = await f.StartRunAsync(session);
        var events = $"/web-api/ai/runs/{run}/events";

        using (var unknown = await f.Get($"/web-api/ai/runs/{Guid.NewGuid()}/events")) Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, f.Address(events));
        using var response = await f.Browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.All(response.Content.Headers.ContentEncoding, x => Assert.Equal("identity", x));
        var reader = new SseReader(await response.Content.ReadAsStreamAsync(Ct));

        var snapshot = await reader.NextAsync();
        Assert.Equal("snapshot", snapshot.Event);
        Assert.Equal(("snapshot", "queued", 1L), (snapshot.Data.GetProperty("kind").GetString(), snapshot.Data.GetProperty("snapshot").GetProperty("status").GetString(),
            snapshot.Data.GetProperty("snapshot").GetProperty("throughSequence").GetInt64()));
        var end = await reader.NextAsync();
        Assert.Equal(("snapshot", "1", "snapshot_end"), (end.Event, end.Id, end.Data.GetProperty("kind").GetString()));

        // A cancellation without the antiforgery token is refused; with it the run ends and the stream delivers the terminal event.
        using (var forged = await f.Post($"/web-api/ai/runs/{run}/cancel", new { })) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var cancelled = await f.Post($"/web-api/ai/runs/{run}/cancel", new { }, session.AntiforgeryToken))
            Assert.Equal("cancelled", (await cancelled.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("outcome").GetString());
        var terminal = await reader.NextAsync();
        Assert.Equal(("event", "2"), (terminal.Event, terminal.Id));
        var payload = terminal.Data.GetProperty("event").GetProperty("payload");
        Assert.Equal(("run_completed", "cancelled"), (payload.GetProperty("kind").GetString(), payload.GetProperty("outcome").GetString()));
        Assert.Null(await reader.TryNextAsync());

        // A reconnect resumes after Last-Event-ID: the run ended at it, so nothing follows.
        using var resume = new HttpRequestMessage(HttpMethod.Get, f.Address(events));
        resume.Headers.Add("Last-Event-ID", "1");
        using var resumed = await f.Browser.SendAsync(resume, HttpCompletionOption.ResponseHeadersRead, Ct);
        var replayed = await new SseReader(await resumed.Content.ReadAsStreamAsync(Ct)).NextAsync();
        Assert.Equal(("event", "2"), (replayed.Event, replayed.Id));
    }

    // A started tool's arguments and a completed tool's evidence entries reach the browser as stored, so the timeline shows each call and
    // citations resolve while the answer streams.
    [Fact]
    public async Task A_started_tool_streams_its_arguments_and_a_completed_one_its_evidence_entries()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var run = await f.StartRunAsync(session);
        await using (var db = f.TenantDb(session.ActorId))
        {
            var row = await db.AgentRuns.SingleAsync(x => x.Id == run, Ct);
            var (instance, tool) = (Guid.NewGuid(), Guid.NewGuid());
            db.AgentStreamEvents.Add(new()
            {
                TenantId = row.TenantId, RunId = run, Sequence = ++row.LastEventSequence, ExecutionVersion = 0, CreatedAt = DateTimeOffset.UtcNow,
                Payload = new ToolStartedEvent { AgentInstanceId = instance, ToolInvocationId = tool, Name = "read_file", Arguments = """{"path":"src/a.cs"}""" }
            });
            db.AgentStreamEvents.Add(new()
            {
                TenantId = row.TenantId, RunId = run, Sequence = ++row.LastEventSequence, ExecutionVersion = 0, CreatedAt = DateTimeOffset.UtcNow,
                Payload = new ToolCompletedEvent
                {
                    AgentInstanceId = instance, ToolInvocationId = tool, ResultCount = 1, DurationMilliseconds = 5,
                    Evidence =
                    [
                        new()
                        {
                            Key = "c3", Kind = EvidenceKind.Source, RepositoryId = 42, RepositoryName = "github.com/corfedo/alpha", Revision = new string('a', 40),
                            Path = "src/a.cs", Lines = [new() { Start = 4, End = 9 }]
                        }
                    ]
                }
            });
            await db.SaveChangesAsync(Ct);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, f.Address($"/web-api/ai/runs/{run}/events"));
        request.Headers.Add("Last-Event-ID", "1");
        using var response = await f.Browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        var reader = new SseReader(await response.Content.ReadAsStreamAsync(Ct));
        var started = await reader.UntilPayloadAsync("tool_started");
        Assert.Equal(("read_file", """{"path":"src/a.cs"}"""), (started.GetProperty("name").GetString(), started.GetProperty("arguments").GetString()));
        var completed = await reader.UntilPayloadAsync("tool_completed");
        var entry = Assert.Single(completed.GetProperty("evidence").EnumerateArray());
        Assert.Equal(("c3", "source", "42", "github.com/corfedo/alpha", "src/a.cs", 4, 9),
            (entry.GetProperty("key").GetString(), entry.GetProperty("kind").GetString(), entry.GetProperty("repositoryId").GetString(),
                entry.GetProperty("repositoryName").GetString(), entry.GetProperty("path").GetString(),
                entry.GetProperty("lines")[0].GetProperty("start").GetInt32(), entry.GetProperty("lines")[0].GetProperty("end").GetInt32()));
    }

    // The route admits a full client tool result, larger than other Web API requests; the run has no open call, so it is not found.
    [Fact]
    public async Task Client_tool_results_need_the_antiforgery_token_and_admit_a_full_result()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var run = await f.StartRunAsync(session);
        var path = $"/web-api/ai/runs/{run}/client-tool-results";
        var result = new { toolInvocationId = Guid.NewGuid(), result = new { text = new string('x', 40 * 1024) } };

        using (var forged = await f.Post(path, new { toolInvocationId = Guid.NewGuid(), result = 1 })) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var submitted = await f.Post(path, result, session.AntiforgeryToken))
        {
            Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
            Assert.Equal("not_found", (await submitted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("outcome").GetString());
        }
        using var invalid = await f.Post(path, new { toolInvocationId = Guid.NewGuid() }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    // A browser session runs a client tool for a run it started, with an executor running the run in its own process: the call reaches the
    // browser over the event stream, the session's result is accepted through the Web API, and the run continues with it to its end.
    [Fact]
    public async Task An_accepted_client_tool_result_through_the_web_api_continues_the_run()
    {
        await using var f = await AiWebFixture.CreateAsync(true);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        using var executor = await f.StartExecutorAsync();
        var run = await f.StartRunAsync(session, [AiWebFixture.OpenEditor]);

        using var request = new HttpRequestMessage(HttpMethod.Get, f.Address($"/web-api/ai/runs/{run}/events"));
        using var response = await f.Browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        var reader = new SseReader(await response.Content.ReadAsStreamAsync(Ct));
        var call = await reader.UntilPayloadAsync("wait_started");
        Assert.Equal((AiWebFixture.OpenEditor.Name, """{"path":"src/a.cs"}"""), (call.GetProperty("name").GetString(), call.GetProperty("arguments").GetString()));
        var invocation = call.GetProperty("toolInvocationId").GetGuid();

        using (var submitted = await f.Post($"/web-api/ai/runs/{run}/client-tool-results",
            new { toolInvocationId = invocation, result = new { opened = true } }, session.AntiforgeryToken))
            Assert.Equal("accepted", (await submitted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("outcome").GetString());
        Assert.Equal("completed", (await reader.UntilPayloadAsync("run_completed")).GetProperty("outcome").GetString());

        await using var db = f.TenantDb(session.ActorId);
        var ended = await db.AgentRuns.SingleAsync(x => x.Id == run, Ct);
        Assert.Equal((AgentRunOutcome.Completed, session.SessionId), (ended.Outcome, ended.ContinuityId));
        Assert.Equal(AgentWaitOutcome.Result, (await db.AgentWaits.SingleAsync(x => x.RunId == run, Ct)).Outcome);
        var result = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == invocation, Ct);
        Assert.Equal(("""{"opened":true}""", false), (result.Content, result.IsError));
    }
}
