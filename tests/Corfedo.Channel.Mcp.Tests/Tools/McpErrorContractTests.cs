using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;

namespace Corfedo.Channel.Mcp.Tests.Tools;

[Trait("Category", "Integration")]
public sealed class McpErrorContractTests
{
    [Fact]
    public async Task Application_and_binding_failures_are_sanitized_text_only_tool_errors_and_protocol_errors_remain_sdk_owned()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync("mcp-errors");
        var issuer = await world.StartIssuerAsync();
        var token = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri, clientId: OAuthWorld.ClientId("mcp-errors"));
        var failures = new FailureGateway();
        var server = await McpTestServer.StartAsync(world, f.Serving.Forge, false, gatewayOverride: failures);
        using var client = McpHttp.Client(server, token.AccessToken);
        foreach (var code in Enum.GetValues<FailureCode>())
        {
            failures.Error = new OperationFailure(code, "private source or credential details");
            var result = await McpHttp.CallAsync(client, "search_code", new { query = "needle" });
            Assert.True(result.GetProperty("isError").GetBoolean()); Assert.False(result.TryGetProperty("structuredContent", out _));
            var failure = McpHttp.Failure(result);
            // An argument failure says which argument to correct; other failures use the fixed message of their code.
            Assert.Equal(code.PublicName(), failure.Code);
            if (code == FailureCode.InvalidArgument) Assert.Equal("private source or credential details", failure.Message);
            else Assert.DoesNotContain("private", failure.Message);
            Assert.Equal(code is FailureCode.ResourceExhausted or FailureCode.Unavailable ? 1 : (int?)null, failure.RetryAfterSeconds);
        }
        foreach (var error in new Exception[] { new ArgumentException("private"), new JsonException("private"), new InvalidOperationException("private") })
        {
            failures.Error = error;
            var result = await McpHttp.CallAsync(client, "search_code", new { query = "needle" });
            Assert.Equal(error is InvalidOperationException ? "internal" : "invalid_argument", McpHttp.Failure(result).Code);
        }
        var calls = failures.Calls;
        // Arguments are bound before any Gateway call: missing, mistyped, out of bounds and unknown arguments are invalid.
        foreach (var arguments in new object[] { new { }, new { query = (string?)null }, new { query = 7 }, new { query = "needle", limit = 0 },
            new { query = "needle", limit = 21 }, new { query = "needle", regex = true }, new { query = "needle", options = new { deadlineMilliseconds = 1 } },
            new { query = "needle", caseMode = "yes" }, new { query = "needle", next = "n" } })
            Assert.True(McpHttp.Failure(await McpHttp.CallAsync(client, "search_code", arguments)).Code == "invalid_argument", JsonSerializer.Serialize(arguments));
        Assert.Equal(calls, failures.Calls);
        Assert.Contains("limit", McpHttp.Failure(await McpHttp.CallAsync(client, "search_code", new { query = "needle", limit = 21 })).Message);
        Assert.Contains("next", McpHttp.Failure(await McpHttp.CallAsync(client, "search_code", new { query = "needle", next = "n" })).Message);
        await McpHttp.CallAsync(client, "search_code", new { query = "code that retries requests repo:a", limit = 5, continuation = "n" });
        var search = Assert.IsType<SearchCodeRequest>(failures.Request);
        Assert.Equal("code that retries requests repo:a", search.Query); Assert.Null(search.Scope); Assert.Equal("n", search.Continuation);
        Assert.Equal(new SearchCodeOptions { PageSize = 5, SnippetBytes = 2048 }, search.Options);
        await McpHttp.CallAsync(client, "search_code", new { query = "needle", repositories = new[] { "owner/repo", "owner/*" } });
        Assert.Equal([new RepositoryNameSelector { Name = "owner/repo" }, new RepositoryGlobSelector { Pattern = "owner/*" }],
            Assert.IsType<SearchCodeRequest>(failures.Request).Scope!.Repositories);
        foreach (var name in new[] { "does_not_exist", "read_context", "grep_code", "connection_info" })
        {
            using var unknown = await McpHttp.SendAsync(client, "tools/call", McpHttp.Parameters(name), TestContext.Current.CancellationToken);
            Assert.Equal(System.Net.HttpStatusCode.OK, unknown.StatusCode);
            var envelope = Envelope(await unknown.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(-32602, envelope.GetProperty("error").GetProperty("code").GetInt32());
            Assert.False(envelope.TryGetProperty("result", out _));
        }
        using var malformed = await client.PostAsync("/mcp", new StringContent("{", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, malformed.StatusCode);
        using var malformedBody = JsonDocument.Parse(await malformed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(malformedBody.RootElement.TryGetProperty("error", out _));
        Assert.False(malformedBody.RootElement.TryGetProperty("result", out _));
    }

    private static JsonElement Envelope(string text)
    {
        var data = text.Split('\n').Where(line => line.StartsWith("data: ")).Select(line => line[6..]).Last();
        using var document = JsonDocument.Parse(data);
        return document.RootElement.Clone();
    }

    public sealed class FailureGateway : IGateway
    {
        public Exception Error { get; set; } = new InvalidOperationException();
        public int Calls { get; private set; }
        public object? Request { get; private set; }

        public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
        {
            Assert.IsType<SearchCodeRequest>(operation);
            Calls++;
            Request = operation;
            return ValueTask.FromException<T>(Error);
        }

        public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
