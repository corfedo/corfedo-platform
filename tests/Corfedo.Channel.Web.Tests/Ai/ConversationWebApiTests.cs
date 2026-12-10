using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Web.Tests.Ai;

/// <summary>
/// The send, retry, profile, usage, conversation and conversation file routes of the Web API on the workspace host, and the evidence of a tool's
/// trace node, with AI API in process. No executor runs, so a started run stays queued until it is cancelled.
/// </summary>
[Trait("Category", "Integration")]
// Each test takes a workspace of its own on hosts the class shares.
public sealed class ConversationWebApiTests(AiWebHosts hosts) : IClassFixture<AiWebHosts>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Mutations_need_the_antiforgery_token()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var conversation = Guid.NewGuid();
        (string Path, object Body)[] mutations =
        [
            ("/web-api/ai/runs", new { clientMessageId = Guid.NewGuid(), text = "Where?", profileId = f.Profile }),
            ($"/web-api/ai/runs/{Guid.NewGuid()}/retry", new { profileId = f.Profile }),
            ($"/web-api/ai/conversations/{conversation}", new { title = "Renamed", expectedRevision = "1" }),
            ($"/web-api/ai/conversations/{conversation}/delete", new { })
        ];
        foreach (var (path, body) in mutations)
        {
            using var forged = await f.Post(path, body);
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        }
        using var list = await f.Get("/web-api/ai/conversations");
        Assert.Empty((await ReadAsync(list)).GetProperty("conversations").EnumerateArray());
    }

    [Fact]
    public async Task A_conversation_is_started_listed_read_renamed_and_deleted()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var csrf = session.AntiforgeryToken;

        var profiles = (await ReadAsync(await f.Get("/web-api/ai/profiles"))).GetProperty("profiles").EnumerateArray().ToArray();
        Assert.Equal((f.Profile, "Default"), (Assert.Single(profiles).GetProperty("profileId").GetGuid(), profiles[0].GetProperty("name").GetString()));
        var usage = await ReadAsync(await f.Get("/web-api/ai/usage"));
        Assert.Equal((0m, false), (usage.GetProperty("amount").GetDecimal(), usage.GetProperty("tenantLimitReached").GetBoolean()));

        var send = new
        {
            clientMessageId = Guid.NewGuid(), text = "Where is the index built?\nDetails follow.", profileId = f.Profile,
            contextReferences = new object[]
            {
                new { kind = "search", text = "repo:main index", caseSensitive = true, label = "index" },
                new { kind = "package", ecosystem = "Npm", packageName = "lodash", version = "4.17.21", label = "lodash 4.17.21" }
            }
        };
        var started = await ReadAsync(await f.Post("/web-api/ai/runs", send, csrf));
        Assert.Equal("started", started.GetProperty("outcome").GetString());
        var (conversation, run) = (started.GetProperty("conversationId").GetGuid(), started.GetProperty("runId").GetGuid());
        // A resend with the same client message ID returns the stored message and run.
        var resent = await ReadAsync(await f.Post("/web-api/ai/runs", send, csrf));
        Assert.Equal((conversation, run), (resent.GetProperty("conversationId").GetGuid(), resent.GetProperty("runId").GetGuid()));

        var listed = Assert.Single((await ReadAsync(await f.Get("/web-api/ai/conversations?q=INDEX"))).GetProperty("conversations").EnumerateArray());
        Assert.Equal((conversation, "Where is the index built?", true, "1", "Web"), (listed.GetProperty("conversationId").GetGuid(),
            listed.GetProperty("title").GetString(), listed.GetProperty("running").GetBoolean(), listed.GetProperty("revision").GetString(),
            listed.GetProperty("source").GetString()));
        Assert.Empty((await ReadAsync(await f.Get("/web-api/ai/conversations?q=absent"))).GetProperty("conversations").EnumerateArray());
        // The list holds Web conversations unless another source is asked for.
        Assert.Empty((await ReadAsync(await f.Get("/web-api/ai/conversations?source=Slack"))).GetProperty("conversations").EnumerateArray());
        Assert.Single((await ReadAsync(await f.Get("/web-api/ai/conversations?source=All"))).GetProperty("conversations").EnumerateArray());

        var read = await ReadAsync(await f.Get($"/web-api/ai/conversations/{conversation}?limit=10"));
        Assert.Equal(JsonValueKind.Null, read.GetProperty("earlierBeforeOrdinal").ValueKind);
        var message = Assert.Single(read.GetProperty("messages").EnumerateArray());
        Assert.Equal((send.clientMessageId, 1, "Default", "all"), (message.GetProperty("clientMessageId").GetGuid(), message.GetProperty("ordinal").GetInt32(),
            message.GetProperty("profileName").GetString(), message.GetProperty("sources").GetProperty("mode").GetString()));
        // The message keeps its typed references as sent.
        var references = message.GetProperty("contextReferences").EnumerateArray().ToArray();
        Assert.Equal(("search", "repo:main index", true), (references[0].GetProperty("kind").GetString(), references[0].GetProperty("text").GetString(),
            references[0].GetProperty("caseSensitive").GetBoolean()));
        Assert.Equal(("package", "Npm", "lodash", "4.17.21"), (references[1].GetProperty("kind").GetString(), references[1].GetProperty("ecosystem").GetString(),
            references[1].GetProperty("packageName").GetString(), references[1].GetProperty("version").GetString()));
        var queued = Assert.Single(message.GetProperty("runs").EnumerateArray());
        Assert.Equal((run, "queued", "1", 0, 0), (queued.GetProperty("runId").GetGuid(), queued.GetProperty("status").GetString(),
            queued.GetProperty("lastEventSequence").ToString(), queued.GetProperty("steps").GetArrayLength(), queued.GetProperty("tools").GetArrayLength()));

        // A rename at a stale revision conflicts; at the current one it returns the next revision.
        using (var stale = await f.Post($"/web-api/ai/conversations/{conversation}", new { title = "Index", expectedRevision = "7" }, csrf))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var renamed = await ReadAsync(await f.Post($"/web-api/ai/conversations/{conversation}", new { title = "Index build", expectedRevision = "1" }, csrf));
        Assert.Equal("2", renamed.GetProperty("revision").GetString());

        // Deleting the conversation cancels its queued run; it is then neither listed nor readable.
        var deleted = await ReadAsync(await f.Post($"/web-api/ai/conversations/{conversation}/delete", new { }, csrf));
        Assert.Equal("cancelled", deleted.GetProperty("runCancellation").GetString());
        Assert.Empty((await ReadAsync(await f.Get("/web-api/ai/conversations"))).GetProperty("conversations").EnumerateArray());
        using (var gone = await f.Get($"/web-api/ai/conversations/{conversation}")) Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        using (var retry = await f.Post($"/web-api/ai/runs/{run}/retry", new { profileId = f.Profile }, csrf)) Assert.Equal(HttpStatusCode.NotFound, retry.StatusCode);
    }

    [Fact]
    public async Task A_send_at_the_actor_limit_returns_the_limit_and_starts_nothing()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var month = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
        await using (var db = f.TenantDb(session.ActorId))
        {
            var connection = await db.AiProviderConnections.SingleAsync(Ct);
            db.Add(new Corfedo.Data.Entities.Ai.AiModelPrice
            {
                TenantId = connection.TenantId, ProviderConnectionId = connection.ProviderConnectionId, Model = "claude-haiku-5-5", InputPerMillion = 1m,
                OutputPerMillion = 1m
            });
            db.AiTenantSettings.Add(new() { TenantId = connection.TenantId, Revision = 1, ActorMonthlyLimit = 2m });
            db.AiActorMonthlySpend.Add(new() { TenantId = connection.TenantId, ActorId = session.ActorId, Month = month, Amount = 2.5m });
            await db.SaveChangesAsync(Ct);
        }

        var usage = await ReadAsync(await f.Get("/web-api/ai/usage"));
        Assert.Equal((2.5m, 2m), (usage.GetProperty("amount").GetDecimal(), usage.GetProperty("limit").GetDecimal()));
        var refused = await ReadAsync(await f.Post("/web-api/ai/runs", new { clientMessageId = Guid.NewGuid(), text = "Where?", profileId = f.Profile },
            session.AntiforgeryToken));
        Assert.Equal(("limit_exceeded", "actor"), (refused.GetProperty("outcome").GetString(), refused.GetProperty("limit").GetProperty("scope").GetString()));
        Assert.Equal(new DateTimeOffset(month.AddMonths(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            refused.GetProperty("limit").GetProperty("resetsAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, refused.GetProperty("runId").ValueKind);
        Assert.Empty((await ReadAsync(await f.Get("/web-api/ai/conversations"))).GetProperty("conversations").EnumerateArray());
    }

    // A conversation's files list every version newest first with the message that wrote it; a version downloads as an attachment, in full
    // also when it spans several chunks. Versions and conversations that do not exist are not found. A run shows the artifacts it returned.
    [Fact]
    public async Task A_conversations_files_are_listed_and_downloaded()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var started = await ReadAsync(await f.Post("/web-api/ai/runs", new { clientMessageId = Guid.NewGuid(), text = "Write a report.", profileId = f.Profile },
            session.AntiforgeryToken));
        var (conversation, run) = (started.GetProperty("conversationId").GetGuid(), started.GetProperty("runId").GetGuid());
        var draft = "# Report\n\nDraft.\n"u8.ToArray();
        // Larger than one chunk of the stream between the roles.
        var report = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("| repository | files |\n", 120_000)));
        await using (var db = f.TenantDb(session.ActorId))
        {
            var tenant = (await db.Conversations.SingleAsync(x => x.ConversationId == conversation, Ct)).TenantId;
            var workspace = new Workspace { WorkspaceId = Guid.NewGuid(), TenantId = tenant, ConversationId = conversation, CreatedAt = DateTimeOffset.UtcNow };
            db.Workspaces.Add(workspace);
            foreach (var (version, content) in new[] { (1, draft), (2, report) })
                db.WorkspaceFiles.Add(new()
                {
                    TenantId = tenant, ConversationId = conversation, WorkspaceId = workspace.WorkspaceId, Path = "reports/q3 report.md", Version = version,
                    MediaType = "text/markdown", ByteSize = content.Length, LineCount = content.Count(x => x == (byte)'\n'), ContentHash = SHA256.HashData(content),
                    Content = content, RunId = run, CreatedAt = DateTimeOffset.UtcNow
                });
            var root = await db.AgentInstances.SingleAsync(x => x.RunId == run && x.ParentInvocationId == null, Ct);
            var call = new ToolInvocation
            {
                ToolInvocationId = Guid.NewGuid(), TenantId = tenant, RunId = run, AgentInstanceId = root.AgentInstanceId, StepNumber = 1, Name = "return_artifact",
                State = ToolInvocationState.Completed, StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow
            };
            db.ToolInvocations.Add(call);
            db.AgentArtifacts.Add(new()
            {
                ArtifactId = Guid.NewGuid(), TenantId = tenant, ConversationId = conversation, RunId = run, ToolInvocationId = call.ToolInvocationId,
                WorkspaceId = workspace.WorkspaceId, Path = "reports/q3 report.md", Version = 1, Name = "Q3 report", CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(Ct);
        }

        // The run that returned the first version shows it as its artifact.
        var thread = await ReadAsync(await f.Get($"/web-api/ai/conversations/{conversation}"));
        var artifact = Assert.Single(thread.GetProperty("messages")[0].GetProperty("runs")[0].GetProperty("artifacts").EnumerateArray());
        Assert.Equal(("Q3 report", "reports/q3 report.md", 1, "text/markdown", draft.Length), (artifact.GetProperty("name").GetString(),
            artifact.GetProperty("path").GetString(), artifact.GetProperty("version").GetInt32(), artifact.GetProperty("mediaType").GetString(),
            artifact.GetProperty("size").GetInt32()));

        var file = Assert.Single((await ReadAsync(await f.Get($"/web-api/ai/conversations/{conversation}/files"))).GetProperty("files").EnumerateArray());
        Assert.Equal("reports/q3 report.md", file.GetProperty("path").GetString());
        Assert.Equal([(2, report.Length, 120_000, 1), (1, draft.Length, 3, 1)], file.GetProperty("versions").EnumerateArray().Select(x => (
            x.GetProperty("version").GetInt32(), x.GetProperty("size").GetInt32(), x.GetProperty("lineCount").GetInt32(), x.GetProperty("messageOrdinal").GetInt32())));

        foreach (var (version, content) in new[] { (1, draft), (2, report) })
        {
            using var download = await f.Get($"/web-api/ai/conversations/{conversation}/files/content?path=reports%2Fq3%20report.md&version={version}");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(content, await download.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal(("text/markdown", content.Length), (download.Content.Headers.ContentType?.MediaType, (int?)download.Content.Headers.ContentLength));
            Assert.Equal(("attachment", "q3 report.md"), (download.Content.Headers.ContentDisposition?.DispositionType,
                download.Content.Headers.ContentDisposition?.FileNameStar));
            Assert.Equal("nosniff", Assert.Single(download.Headers.GetValues("X-Content-Type-Options")));
            Assert.StartsWith("sandbox", Assert.Single(download.Headers.GetValues("Content-Security-Policy")));
        }
        using (var missing = await f.Get($"/web-api/ai/conversations/{conversation}/files/content?path=reports%2Fq3%20report.md&version=3"))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using (var other = await f.Get($"/web-api/ai/conversations/{Guid.NewGuid()}/files")) Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using (var other = await f.Get($"/web-api/ai/conversations/{Guid.NewGuid()}/files/content?path=a.md&version=1"))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    // The conversation read and the tool's trace node name each evidence kind as the browser knows it.
    [Fact]
    public async Task Evidence_of_every_kind_reaches_the_browser_under_its_own_kind()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var started = await ReadAsync(await f.Post("/web-api/ai/runs", new { clientMessageId = Guid.NewGuid(), text = "Which advisories?", profileId = f.Profile },
            session.AntiforgeryToken));
        var (conversation, run) = (started.GetProperty("conversationId").GetGuid(), started.GetProperty("runId").GetGuid());
        ConversationEvidence[] evidence =
        [
            new() { Ordinal = 1, Kind = EvidenceKind.Repository, RepositoryId = 42 },
            new() { Ordinal = 2, Kind = EvidenceKind.Source, RepositoryId = 42, Revision = new string('a', 40), Path = "src/a.cs" },
            new() { Ordinal = 3, Kind = EvidenceKind.Directory, RepositoryId = 42, Revision = new string('a', 40), Path = "src" },
            new() { Ordinal = 4, Kind = EvidenceKind.Finding, RepositoryId = 42, FindingId = 7 },
            new() { Ordinal = 5, Kind = EvidenceKind.Advisory, Advisory = "GHSA-6r78-m64m-qwcf" }
        ];
        Guid tool;
        await using (var db = f.TenantDb(session.ActorId))
        {
            var tenant = (await db.Conversations.SingleAsync(x => x.ConversationId == conversation, Ct)).TenantId;
            var root = await db.AgentInstances.SingleAsync(x => x.RunId == run && x.ParentInvocationId == null, Ct);
            var call = new ToolInvocation
            {
                ToolInvocationId = Guid.NewGuid(), TenantId = tenant, RunId = run, AgentInstanceId = root.AgentInstanceId, StepNumber = 1, Name = "security_advisories",
                State = ToolInvocationState.Completed, StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow
            };
            tool = call.ToolInvocationId;
            db.ToolInvocations.Add(call);
            foreach (var item in evidence)
            {
                (item.TenantId, item.ConversationId) = (tenant, conversation);
                db.ConversationEvidence.Add(item);
                db.EvidenceOccurrences.Add(new()
                {
                    TenantId = tenant, ConversationId = conversation, RunId = run, ToolInvocationId = tool, Ordinal = item.Ordinal, Rank = item.Ordinal - 1
                });
            }
            await db.SaveChangesAsync(Ct);
        }
        string[] kinds = ["repository", "source", "directory", "finding", "advisory"];
        Assert.Equal(Enum.GetValues<EvidenceKind>().Length, evidence.Length);

        var thread = await ReadAsync(await f.Get($"/web-api/ai/conversations/{conversation}"));
        var read = thread.GetProperty("messages")[0].GetProperty("runs")[0].GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Equal(kinds, read.Select(x => x.GetProperty("kind").GetString()));
        Assert.Equal(("GHSA-6r78-m64m-qwcf", "7"), (read[4].GetProperty("advisoryId").GetString(), read[3].GetProperty("findingId").GetString()));

        var node = await ReadAsync(await f.Get($"/web-api/ai/traces/runs/{run}/node?id=tool:{tool:N}"));
        Assert.Equal(kinds, node.GetProperty("evidence").EnumerateArray().Select(x => x.GetProperty("kind").GetString()));
    }

    // An administrator adds a provider and a profile on it, which members can then choose; the API key is never returned.
    [Fact]
    public async Task An_administrator_creates_a_provider_and_a_profile_members_can_choose()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;
        var provider = new { name = "Mock", kind = "Anthropic", credential = new { apiKey = new { key = "sk-mock-key" } } };
        using (var forged = await f.Post("/web-api/ai/providers", provider)) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);

        var created = await ReadAsync(await f.Post("/web-api/ai/providers", provider, csrf));
        Assert.Equal(("Mock", "Anthropic", true), (created.GetProperty("name").GetString(), created.GetProperty("kind").GetString(), created.GetProperty("enabled").GetBoolean()));
        using (var listed = await f.Get("/web-api/ai/providers"))
        {
            var text = await listed.Content.ReadAsStringAsync(Ct);
            Assert.Contains(created.GetProperty("providerConnectionId").GetGuid().ToString(), text);
            Assert.DoesNotContain("sk-mock-key", text);
        }

        var profile = await ReadAsync(await f.Post("/web-api/ai/profiles", new
        {
            name = "Mock",
            settings = new { providerConnectionId = created.GetProperty("providerConnectionId").GetGuid(), model = "claude-haiku-5-5", tools = new[] { "search_code", "read_file" } }
        }, csrf));
        var available = (await ReadAsync(await f.Get("/web-api/ai/profiles"))).GetProperty("profiles").EnumerateArray()
            .Single(x => x.GetProperty("profileId").GetGuid() == profile.GetProperty("profileId").GetGuid());
        Assert.Equal(("Mock", "claude-haiku-5-5"), (available.GetProperty("name").GetString(), available.GetProperty("model").GetString()));
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }
    }
}
