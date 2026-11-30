using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Api.Tests.Ai;

/// <summary>
/// The public AI API over real HTTP with OAuth credentials, the operation transport in process (combined) or over gRPC (split), and an
/// executor process whose model answers by a script.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PublicAiApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A streamed message ends with run.completed carrying the authoritative answer and usage; a repeat of the same request returns the same
    // run, a different request with the same client message ID conflicts, and the run's read, reattach and conversation history agree.
    [Fact]
    public async Task A_message_streams_its_run_to_the_answer_and_repeats_reads_and_reattach_agree()
    {
        await using var f = await AiApiFixture.CreateAsync(true);
        await f.StartExecutorAsync();
        var connection = await f.AuthorizeAsync();
        using var client = f.Client(connection);
        var id = Guid.NewGuid();

        List<SseEvent> events;
        using (var response = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = id, text = "Where is shard selection?", stream = true }))
            events = await AiApiFixture.EventsAsync(response);
        Assert.Equal("run.started", events[0].Event);
        Assert.Null(events[0].Id);
        var run = events[0].Data.GetProperty("runId").GetGuid();
        var conversation = events[0].Data.GetProperty("conversationId").GetGuid();
        Assert.Equal(f.Profile, events[0].Data.GetProperty("profileId").GetGuid());
        Assert.All(events, x => Assert.Equal(x.Event, x.Data.GetProperty("type").GetString()));
        Assert.Contains(events, x => x is { Event: "run.status" } && x.Data.GetProperty("status").GetString() == "running");
        var streamed = string.Concat(events.Where(x => x.Event == "text.delta").Select(x => x.Data.GetProperty("text").GetString()));
        Assert.Equal("Answer to Where is shard selection?", streamed);
        var step = Assert.Single(events, x => x.Event == "step.completed");
        Assert.Equal("stop", step.Data.GetProperty("finish").GetString());
        var completed = events[^1];
        Assert.Equal("run.completed", completed.Event);
        Assert.Equal(completed.Id, completed.Data.GetProperty("sequence").GetString());
        Assert.Equal(("completed", "Answer to Where is shard selection?"),
            (completed.Data.GetProperty("outcome").GetString(), completed.Data.GetProperty("answer").GetString()));
        var usage = completed.Data.GetProperty("usage");
        Assert.Equal(("100", "10", 1, "USD"), (usage.GetProperty("inputTokens").GetString(), usage.GetProperty("outputTokens").GetString(),
            usage.GetProperty("modelCalls").GetInt32(), usage.GetProperty("cost").GetProperty("currency").GetString()));
        // Journal sequences are the SSE ids, contiguous for a fresh run.
        var ids = events.Where(x => x.Id is not null).Select(x => long.Parse(x.Id!, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(ids.Order(), ids);

        // The same request again, without streaming, returns the ended run; another request with the same ID conflicts.
        using (var repeat = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = id, text = "Where is shard selection?" }))
        {
            Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
            var result = await repeat.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal((run, "ended", "completed", "Answer to Where is shard selection?", completed.Id),
                (result.GetProperty("runId").GetGuid(), result.GetProperty("status").GetString(), result.GetProperty("outcome").GetString(),
                    result.GetProperty("answer").GetString(), result.GetProperty("sequence").GetString()));
        }
        using (var conflict = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = id, text = "Where is shard placement?" }))
            await PublicApiServer.ErrorAsync(conflict, HttpStatusCode.Conflict, "client_message_conflict");

        // The run read and a reattach without a cursor are one terminal snapshot; a reattach after the start replays the journal.
        using (var read = await AiApiFixture.GetAsync(client, $"ai/runs/{run}"))
        {
            var snapshot = await read.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(("run.snapshot", "ended", "Answer to Where is shard selection?", completed.Id),
                (snapshot.GetProperty("type").GetString(), snapshot.GetProperty("status").GetString(), snapshot.GetProperty("answer").GetString(),
                    snapshot.GetProperty("sequence").GetString()));
            var text = Assert.Single(snapshot.GetProperty("steps").EnumerateArray());
            Assert.True(text.GetProperty("committed").GetBoolean());
        }
        using (var reattached = await AiApiFixture.GetAsync(client, $"ai/runs/{run}/events"))
            Assert.Equal(["run.snapshot"], (await AiApiFixture.EventsAsync(reattached)).Select(x => x.Event));
        using (var replayed = await AiApiFixture.GetAsync(client, $"ai/runs/{run}/events", lastEventId: "0"))
            Assert.Equal(events.Skip(1).Select(x => (x.Event, x.Id)), (await AiApiFixture.EventsAsync(replayed)).Select(x => (x.Event, x.Id)));

        // The conversation continues through the API, which lists and reads it with the answer.
        using (var next = await AiApiFixture.PostAsync(client, "ai/messages", new { conversationId = conversation, clientMessageId = Guid.NewGuid(), text = "And then?" }))
            Assert.Equal("Answer to And then?", (await next.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("answer").GetString());
        var listed = await client.GetFromJsonAsync<JsonElement>("/api/v1/ai/conversations", ApiJson.Options, Ct);
        Assert.Equal(conversation, Assert.Single(listed.GetProperty("conversations").EnumerateArray()).GetProperty("conversationId").GetGuid());
        var history = await client.GetFromJsonAsync<JsonElement>($"/api/v1/ai/conversations/{conversation}", ApiJson.Options, Ct);
        Assert.Equal(["Answer to Where is shard selection?", "Answer to And then?"],
            history.GetProperty("messages").EnumerateArray().Select(x => x.GetProperty("runs")[0].GetProperty("answer").GetString()));
        await using (var db = f.TenantDb())
            Assert.Equal(ConversationSource.Api, (await db.Conversations.SingleAsync(x => x.ConversationId == conversation, Ct)).Source);
        using (var deleted = await client.DeleteAsync($"/api/v1/ai/conversations/{conversation}", Ct)) Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using (var gone = await client.GetAsync($"/api/v1/ai/conversations/{conversation}", Ct)) await PublicApiServer.ErrorAsync(gone, HttpStatusCode.NotFound, "not_found");
    }

    // The model calls two client tools: the stream reports them and ends with run.requires_action. A partial submission continues the run
    // only to the next run.requires_action for the remaining call; the last result continues it to the answer. A repeat is already_resolved,
    // and another connection of the same actor cannot submit.
    [Fact]
    public async Task Client_tool_calls_round_trip_through_partial_submissions_on_the_originating_connection()
    {
        await using var f = await AiApiFixture.CreateAsync(true);
        await f.StartExecutorAsync();
        var connection = await f.AuthorizeAsync();
        var other = await f.AuthorizeAsync();
        using var client = f.Client(connection);
        using var stranger = f.Client(other);

        List<SseEvent> events;
        using (var response = await AiApiFixture.PostAsync(client, "ai/messages", new
        {
            clientMessageId = Guid.NewGuid(), text = "Open two files in the editor", clientTools = new[] { AiApiFixture.OpenEditor }, stream = true
        }))
            events = await AiApiFixture.EventsAsync(response);
        var conversation = events[0].Data.GetProperty("conversationId").GetGuid();
        var requested = events.Where(x => x.Event == "tool.requested").ToArray();
        Assert.Equal(2, requested.Length);
        Assert.DoesNotContain(events, x => x.Event == "tool.started");
        var required = events[^1];
        Assert.Equal("run.requires_action", required.Event);
        var calls = required.Data.GetProperty("calls").EnumerateArray().ToArray();
        Assert.Equal(requested.Select(x => x.Data.GetProperty("callId").GetGuid()).ToArray(), calls.Select(x => x.GetProperty("callId").GetGuid()).ToArray());
        Assert.Equal("src/a.cs", calls[0].GetProperty("arguments").GetProperty("path").GetString());
        var (first, second) = (calls[0].GetProperty("callId").GetGuid(), calls[1].GetProperty("callId").GetGuid());
        var path = $"ai/conversations/{conversation}/tool-results";

        using (var foreign = await AiApiFixture.PostAsync(stranger, path, new { results = new[] { new { callId = first, output = new { opened = true } } } }))
            await PublicApiServer.ErrorAsync(foreign, HttpStatusCode.BadRequest, "invalid_argument");

        using (var partial = await AiApiFixture.PostAsync(client, path, new
        {
            after = required.Id, results = new[] { new { callId = first, output = (object)"a" } }, stream = true
        }))
        {
            var continued = await AiApiFixture.EventsAsync(partial);
            Assert.Equal("tool_results.outcomes", continued[0].Event);
            Assert.Equal("accepted", continued[0].Data.GetProperty("outcomes")[0].GetProperty("outcome").GetString());
            Assert.Equal("run.requires_action", continued[^1].Event);
            Assert.Equal([second], continued[^1].Data.GetProperty("calls").EnumerateArray().Select(x => x.GetProperty("callId").GetGuid()));
        }

        using (var last = await AiApiFixture.PostAsync(client, path, new { results = new[] { new { callId = second, error = (object)"b" } } }))
        {
            var result = await last.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(("ended", "completed", "accepted"), (result.GetProperty("status").GetString(), result.GetProperty("outcome").GetString(),
                result.GetProperty("outcomes")[0].GetProperty("outcome").GetString()));
            Assert.StartsWith("Opened ", result.GetProperty("answer").GetString());
        }
        using (var repeat = await AiApiFixture.PostAsync(client, path, new { results = new[] { new { callId = first, output = (object)"a" } } }))
        {
            var result = await repeat.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(("alreadyResolved", "ended"), (result.GetProperty("outcomes")[0].GetProperty("outcome").GetString(), result.GetProperty("status").GetString()));
        }
    }

    // A root attempt that discards streamed text is text.discarded on every replay; one that resumes after a wait is not. A text-delta
    // retention purge resets a reattach to a snapshot that still carries the answer.
    [Fact]
    public async Task Reattach_replays_discarded_text_from_the_journal_and_resets_to_a_snapshot_after_purged_text()
    {
        await using var f = await AiApiFixture.CreateAsync(remote: false);
        var connection = await f.AuthorizeAsync();
        using var client = f.Client(connection);
        // Without an executor the run stays open; its root's attempts are journaled here as executors journal them.
        Guid waiting;
        using (var response = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q", stream = true }))
            waiting = (await new SseReader(await response.Content.ReadAsStreamAsync(Ct)).TryNextAsync())!.Data.GetProperty("runId").GetGuid();
        await using (var db = f.TenantDb())
        {
            var row = await db.AgentRuns.SingleAsync(x => x.Id == waiting, Ct);
            var root = await db.AgentInstances.Where(x => x.RunId == waiting && x.ParentInvocationId == null).Select(x => x.AgentInstanceId).SingleAsync(Ct);
            foreach (var payload in new AgentEventPayload[]
            {
                new AttemptStartedEvent { AgentInstanceId = root, AttemptNumber = 1 }, new TextDeltaEvent { StepNumber = 1, Text = "lost" },
                new AttemptStartedEvent { AgentInstanceId = root, AttemptNumber = 2, DiscardedStepNumber = 1 }, new TextDeltaEvent { StepNumber = 1, Text = "kept" },
                new AttemptStartedEvent { AgentInstanceId = root, AttemptNumber = 3 }
            })
                db.AgentStreamEvents.Add(new()
                {
                    TenantId = row.TenantId, RunId = waiting, Sequence = ++row.LastEventSequence, ExecutionVersion = 0, CreatedAt = DateTimeOffset.UtcNow, Payload = payload
                });
            await db.SaveChangesAsync(Ct);
        }
        using (var replayed = await AiApiFixture.GetAsync(client, $"ai/runs/{waiting}/events?after=0"))
        {
            var reader = new SseReader(await replayed.Content.ReadAsStreamAsync(Ct));
            List<SseEvent> events = [];
            while (events.Count(x => x.Event == "text.delta") < 2) events.Add((await reader.TryNextAsync())!);
            Assert.Equal([("text.delta", "lost"), ("text.discarded", "1"), ("text.delta", "kept")],
                events.Where(x => x.Event.StartsWith("text.", StringComparison.Ordinal))
                    .Select(x => (x.Event, x.Event == "text.discarded" ? x.Data.GetProperty("step").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : x.Data.GetProperty("text").GetString())));
        }
        using (var cancelled = await AiApiFixture.PostAsync(client, $"ai/runs/{waiting}/cancel", new { }))
            Assert.Equal("cancelled", (await cancelled.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("outcome").GetString());

        await f.StartExecutorAsync();
        Guid run;
        using (var response = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Question" }))
            run = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("runId").GetGuid();
        // The purge deletes the deltas and moves the replay floor past them, as the retention sweep does.
        await using (var db = f.TenantDb())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE ai.runs SET "ReplayFloor" = "LastEventSequence" WHERE "Id" = {run}""", Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM ai.events WHERE "RunId" = {run} AND "Kind" = {(short)AgentEventKind.TextDelta}""", Ct);
        }
        using var reset = await AiApiFixture.GetAsync(client, $"ai/runs/{run}/events?after=0");
        var snapshot = Assert.Single(await AiApiFixture.EventsAsync(reset));
        Assert.Equal(("run.snapshot", "ended", "Answer to Question"),
            (snapshot.Event, snapshot.Data.GetProperty("status").GetString(), snapshot.Data.GetProperty("answer").GetString()));
        Assert.Equal("Answer to Question", Assert.Single(snapshot.Data.GetProperty("steps").EnumerateArray()).GetProperty("text").GetString());
    }

    // A personal API key created with AI access sends a message whose run completes; a key with code read only is refused.
    [Fact]
    public async Task An_api_key_with_ai_access_sends_a_message_and_one_without_it_is_refused()
    {
        await using var f = await AiApiFixture.CreateAsync(remote: false);
        await f.StartExecutorAsync();
        using var signing = new ApiKeySigningKey();
        using var proof = new DpopKey();
        using var protocol = f.Issuer.Client();
        async Task<HttpClient> KeyClientAsync(string label, IReadOnlyList<string> capabilities)
        {
            var key = await ApiKeyWorld.CreateAsync(f.World, label, f.World.Identity.Tenant, signing, f.World.Identity.Actor,
                expiresAt: DateTimeOffset.UtcNow.AddDays(30), capabilities: capabilities);
            var tokens = await OAuthClient.AssertionAsync(protocol, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof);
            Assert.True(tokens.Succeeded, tokens.Error);
            return proof.Client(f.Api, tokens.AccessToken!);
        }

        using (var reader = await KeyClientAsync("Code", [ClientScopes.RepositoriesCodeRead]))
        using (var refused = await AiApiFixture.PostAsync(reader, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q" }))
            Assert.Equal("corfedo:ai:invoke", (await PublicApiServer.ErrorAsync(refused, HttpStatusCode.Forbidden, "missing_scope")).Scope);
        using var client = await KeyClientAsync("AI", [ClientScopes.RepositoriesCodeRead, ClientScopes.AiInvoke]);
        using var response = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q", stream = true });
        var completed = (await AiApiFixture.EventsAsync(response))[^1];
        Assert.Equal(("run.completed", "Answer to Q"), (completed.Event, completed.Data.GetProperty("answer").GetString()));
    }

    // AI endpoints need corfedo:ai:invoke, and a start also the code read its tools use; refused starts are typed conflicts; conversations of
    // other channels are not found; a browser cookie is not a credential.
    [Fact]
    public async Task Scopes_typed_start_refusals_and_cookies_follow_the_public_error_model()
    {
        await using var f = await AiApiFixture.CreateAsync(remote: false);
        using (var reader = f.Client(await f.AuthorizeAsync("corfedo:repositories:code:read")))
        using (var refused = await AiApiFixture.GetAsync(reader, "ai/profiles"))
            Assert.Equal("corfedo:ai:invoke", (await PublicApiServer.ErrorAsync(refused, HttpStatusCode.Forbidden, "missing_scope")).Scope);
        using (var ai = f.Client(await f.AuthorizeAsync("corfedo:ai:invoke")))
        {
            var profiles = await ai.GetFromJsonAsync<JsonElement>("/api/v1/ai/profiles", ApiJson.Options, Ct);
            Assert.Equal(f.Profile, Assert.Single(profiles.GetProperty("profiles").EnumerateArray()).GetProperty("profileId").GetGuid());
            using var start = await AiApiFixture.PostAsync(ai, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q" });
            Assert.Equal("corfedo:repositories:code:read", (await PublicApiServer.ErrorAsync(start, HttpStatusCode.Forbidden, "missing_scope")).Scope);
        }

        using var client = f.Client(await f.AuthorizeAsync());
        // Corfedo AI answers over the API only while an administrator turns it on, and only with the channel's profile.
        await f.SetApiAgentAsync(false);
        using (var off = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q" }))
            await PublicApiServer.ErrorAsync(off, HttpStatusCode.Forbidden, "permission_denied");
        using (var offProfiles = await AiApiFixture.GetAsync(client, "ai/profiles"))
            Assert.Empty((await offProfiles.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("profiles").EnumerateArray());
        await f.SetApiAgentAsync(true);
        // A request names no profile: the property is not part of the request.
        using (var another = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q", profileId = Guid.NewGuid() }))
            await PublicApiServer.ErrorAsync(another, HttpStatusCode.BadRequest, "invalid_argument");
        // No executor runs, so the run stays queued and the conversation busy; the channel's profile was used.
        Guid conversation, run;
        using (var started = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q", stream = true }))
        {
            var reader = new SseReader(await started.Content.ReadAsStreamAsync(Ct));
            var first = (await reader.TryNextAsync())!;
            Assert.Equal(f.Profile, first.Data.GetProperty("profileId").GetGuid());
            (conversation, run) = (first.Data.GetProperty("conversationId").GetGuid(), first.Data.GetProperty("runId").GetGuid());
        }
        using (var busy = await AiApiFixture.PostAsync(client, "ai/messages", new { conversationId = conversation, clientMessageId = Guid.NewGuid(), text = "Q" }))
            await PublicApiServer.ErrorAsync(busy, HttpStatusCode.Conflict, "conversation_busy");

        // A conversation that started on another channel is not continued; a start at the workspace's monthly limit names the limit. Limits
        // need priced models.
        var month = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
        await using (var db = f.TenantDb())
        {
            var version = await db.AgentProfileVersions.SingleAsync(x => x.ProfileId == f.Profile, Ct);
            db.AiModelPrices.Add(new()
            {
                TenantId = f.World.Identity.Tenant, ProviderConnectionId = version.ProviderConnectionId, Model = version.Model, InputPerMillion = 1m, OutputPerMillion = 1m
            });
            await db.Conversations.Where(x => x.ConversationId == conversation).ExecuteUpdateAsync(x => x.SetProperty(y => y.Source, ConversationSource.Web), Ct);
            await db.AiTenantSettings.ExecuteUpdateAsync(x => x.SetProperty(y => y.TenantMonthlyLimit, 5m), Ct);
            db.AiTenantMonthlySpend.Add(new() { TenantId = f.World.Identity.Tenant, Month = month, Amount = 5m });
            await db.SaveChangesAsync(Ct);
        }
        using (var other = await AiApiFixture.PostAsync(client, "ai/messages", new { conversationId = conversation, clientMessageId = Guid.NewGuid(), text = "Q" }))
            await PublicApiServer.ErrorAsync(other, HttpStatusCode.Conflict, "other_source");
        // The API reads, watches, cancels and deletes only its own conversations and their runs; the Web conversation and its run stay.
        using (var read = await AiApiFixture.GetAsync(client, $"ai/conversations/{conversation}"))
            await PublicApiServer.ErrorAsync(read, HttpStatusCode.NotFound, "not_found");
        using (var runRead = await AiApiFixture.GetAsync(client, $"ai/runs/{run}"))
            await PublicApiServer.ErrorAsync(runRead, HttpStatusCode.NotFound, "not_found");
        using (var events = await AiApiFixture.GetAsync(client, $"ai/runs/{run}/events"))
            await PublicApiServer.ErrorAsync(events, HttpStatusCode.NotFound, "not_found");
        using (var cancel = await AiApiFixture.PostAsync(client, $"ai/runs/{run}/cancel", new { }))
            await PublicApiServer.ErrorAsync(cancel, HttpStatusCode.NotFound, "not_found");
        using (var deleted = await client.DeleteAsync($"/api/v1/ai/conversations/{conversation}", Ct))
            await PublicApiServer.ErrorAsync(deleted, HttpStatusCode.NotFound, "not_found");
        await using (var db = f.TenantDb())
        {
            Assert.Equal(ConversationState.Active, (await db.Conversations.SingleAsync(x => x.ConversationId == conversation, Ct)).State);
            Assert.Null((await db.AgentRuns.SingleAsync(x => x.Id == run, Ct)).CancellationRequestedAt);
        }
        using (var limited = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q" }))
        {
            var limit = (await PublicApiServer.ErrorAsync(limited, HttpStatusCode.Conflict, "limit_exceeded")).Limit!;
            Assert.Equal((ApiSpendingLimitScope.Tenant, new DateTimeOffset(month.AddMonths(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)),
                (limit.Scope, limit.ResetsAt));
        }

        using var browser = f.Api.Client(host: OAuthClient.Host((await f.AuthorizeAsync()).AccessToken));
        browser.DefaultRequestHeaders.Add("Cookie", "__Host-corfedo-session=anything");
        using (var cookie = await browser.GetAsync("/api/v1/ai/profiles", Ct)) await PublicApiServer.ErrorAsync(cookie, HttpStatusCode.Unauthorized, "unauthenticated");
    }

    // A stream lives until its admitted lifetime ends and then fails retryably as credential_expired; a reattach continues it. A revoked
    // connection ends the stream as permission_denied at the next revalidation.
    [Fact]
    public async Task Streams_end_with_credential_expired_at_their_lifetime_and_permission_denied_after_revocation()
    {
        await using var f = await AiApiFixture.CreateAsync(remote: false, new Dictionary<string, string?>
            { ["Invocation:MaximumStreamLifetime"] = "00:00:05", ["Invocation:StreamRevalidationCadence"] = "00:00:01" });
        var connection = await f.AuthorizeAsync();
        using var client = f.Client(connection);
        Guid run;
        // Without an executor the run stays queued, so the stream waits on heartbeats until its lifetime ends.
        using (var response = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q", stream = true }))
        {
            var events = await AiApiFixture.EventsAsync(response);
            run = events[0].Data.GetProperty("runId").GetGuid();
            Assert.Equal(("error", "credential_expired", true),
                (events[^1].Event, events[^1].Data.GetProperty("code").GetString(), events[^1].Data.GetProperty("retryable").GetBoolean()));
        }
        // Without streaming the wait ends at the same point with the run still open, to be reattached after its sequence.
        using (var waited = await AiApiFixture.PostAsync(client, "ai/messages", new { clientMessageId = Guid.NewGuid(), text = "Q" }))
        {
            var result = await waited.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(("queued", "1"), (result.GetProperty("status").GetString(), result.GetProperty("sequence").GetString()));
            Assert.False(result.TryGetProperty("answer", out var answer) && answer.ValueKind != JsonValueKind.Null);
        }

        using var reattached = await AiApiFixture.GetAsync(client, $"ai/runs/{run}/events");
        var reader = new SseReader(await reattached.Content.ReadAsStreamAsync(Ct));
        Assert.Equal("run.snapshot", (await reader.TryNextAsync())!.Event);
        await f.World.RevokeConnectionAsync(connection.Connection);
        var ended = (await reader.TryNextAsync())!;
        Assert.Equal(("error", "permission_denied", false), (ended.Event, ended.Data.GetProperty("code").GetString(), ended.Data.GetProperty("retryable").GetBoolean()));
    }

    // Sources and references name repositories by name, URL, glob or ID and saved contexts by name; the start stores the resolved IDs.
    // An ambiguous name lists its matches, an unmatched one similar names, and the all mode takes no selection.
    [Fact]
    public async Task Sources_and_references_resolve_repository_and_saved_context_names()
    {
        await using var f = await AiApiFixture.CreateAsync(remote: false);
        await f.StartExecutorAsync();
        long alpha, beta, tool;
        Guid frontend;
        await using (var db = f.TenantDb())
        {
            var repositories = new[] { "corfedo/alpha", "corfedo/beta", "corfedo/tool", "acme/tool" }.Select((name, i) =>
            {
                var repository = CatalogTestData.NewRepository(f.World.Identity.Tenant, "ai-" + i);
                repository.CurrentName = name;
                return repository;
            }).ToArray();
            db.AddRange(repositories);
            await db.SaveChangesAsync(Ct);
            (alpha, beta, tool) = (repositories[0].RepositoryId, repositories[1].RepositoryId, repositories[2].RepositoryId);
            db.RepositoryActorGrants.AddRange(repositories.Select(x => new RepositoryActorGrant
            {
                TenantId = x.TenantId, RepositoryId = x.RepositoryId, ActorId = f.World.Identity.Actor, Role = RepositoryRole.Reader
            }));
            var context = new SavedRepositoryContext { ContextId = Guid.NewGuid(), TenantId = f.World.Identity.Tenant, ActorId = f.World.Identity.Actor, Name = "Frontend" };
            db.AddRange(context, new SavedContextRepository { TenantId = context.TenantId, ContextId = context.ContextId, RepositoryId = tool });
            await db.SaveChangesAsync(Ct);
            frontend = context.ContextId;
        }
        var connection = await f.AuthorizeAsync();
        using var client = f.Client(connection);

        var id = Guid.NewGuid();
        using (var response = await AiApiFixture.PostAsync(client, "ai/messages", new
        {
            clientMessageId = id, text = "Q",
            sources = new { mode = "only", repositories = new object[] { new { kind = "name", name = "alpha" }, new { kind = "glob", pattern = "corfedo/b*" } },
                contexts = new[] { new { name = "frontend" } } },
            references = new object[]
            {
                new { kind = "file", repository = "https://github.com/corfedo/beta.git", revision = new string('a', 40), path = "src/a.cs" },
                new { kind = "repository", repositoryId = alpha.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            }
        }))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using (var db = f.TenantDb())
        {
            var message = await db.ConversationMessages.SingleAsync(x => x.ClientMessageId == id, Ct);
            Assert.Equal(MessageSourceMode.Only, message.SourceRestriction.Mode);
            Assert.Equal([alpha, beta], message.SourceRestriction.RepositoryIds.Order());
            Assert.Equal([frontend], message.SourceRestriction.SavedContextIds);
            Assert.Equal([(beta, "src/a.cs"), (alpha, "github.com/corfedo/alpha")], message.ContextReferences.Select(x => (x.RepositoryId!.Value, x.Label)));
            var run = await db.AgentRuns.SingleAsync(x => x.MessageId == message.MessageId, Ct);
            Assert.Equal([alpha, beta, tool], run.Authority.RepositoryIds.Order());
        }

        using (var ambiguous = await AiApiFixture.PostAsync(client, "ai/messages", new
        {
            clientMessageId = Guid.NewGuid(), text = "Q", references = new[] { new { kind = "repository", repository = "tool" } }
        }))
            Assert.Equal(["github.com/acme/tool", "github.com/corfedo/tool"],
                (await PublicApiServer.ErrorAsync(ambiguous, HttpStatusCode.BadRequest, "ambiguous_repository")).Candidates);
        using (var missing = await AiApiFixture.PostAsync(client, "ai/messages", new
        {
            clientMessageId = Guid.NewGuid(), text = "Q",
            sources = new { mode = "only", repositories = new[] { new { kind = "name", name = "corfedo/alph" } } }
        }))
            Assert.Equal(["github.com/corfedo/alpha"], (await PublicApiServer.ErrorAsync(missing, HttpStatusCode.NotFound, "repository_not_found")).Candidates);
        using (var all = await AiApiFixture.PostAsync(client, "ai/messages", new
        {
            clientMessageId = Guid.NewGuid(), text = "Q", sources = new { mode = "all", repositories = new[] { new { kind = "id", repositoryId = "1" } } }
        }))
            await PublicApiServer.ErrorAsync(all, HttpStatusCode.BadRequest, "invalid_argument");
    }
}
