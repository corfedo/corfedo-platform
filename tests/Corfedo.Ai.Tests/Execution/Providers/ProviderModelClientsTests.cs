using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Corfedo.Ai.Execution.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Tests.Execution.Providers;

[Trait("Category", "Integration")]
public sealed class ProviderModelClientsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The second call meets server errors: the SDK retries it under the one admitted call, then the attempt ends as transient and the
    // recovered instance sends the same request, rebuilt from the stored transcript, byte for byte.
    [Theory]
    [InlineData(AiProviderType.Anthropic, "claude-haiku-5-5", "\"signature\":\"sig-1\"")]
    [InlineData(AiProviderType.OpenAi, "gpt-5", "\"encrypted_content\":\"enc-1\"")]
    [InlineData(AiProviderType.DeepSeek, "deepseek-reasoner", "\"reasoning_content\":\"Find the builder.\"")]
    [InlineData(AiProviderType.OpenRouter, "anthropic/claude-haiku-5-5", "\"data\":\"enc-1\"")]
    [InlineData(AiProviderType.OpenAiCompatible, "local-model", null)]
    [InlineData(AiProviderType.Gemini, "gemini-3-pro", "\"thoughtSignature\":\"sig-1\"")]
    public async Task A_recovered_instance_repeats_the_interrupted_request_byte_for_byte(AiProviderType kind, string modelId, string? reasoning)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var (step, answer) = kind switch
        {
            AiProviderType.Anthropic => (ProviderStreams.Anthropic(), ProviderStreams.Anthropic(answer: true)),
            AiProviderType.OpenAi => (ProviderStreams.Responses(), ProviderStreams.Responses(answer: true)),
            AiProviderType.DeepSeek => (ProviderStreams.ChatCompletions(reasoning: ProviderStreams.DeepSeekReasoning), ProviderStreams.ChatCompletions(answer: true)),
            AiProviderType.OpenRouter => (ProviderStreams.ChatCompletions(reasoning: ProviderStreams.OpenRouterReasoning), ProviderStreams.ChatCompletions(answer: true)),
            AiProviderType.Gemini => (ProviderStreams.Gemini(), ProviderStreams.Gemini(answer: true)),
            _ => (ProviderStreams.ChatCompletions(reasoning: new { reasoning_content = "Hidden." }), ProviderStreams.ChatCompletions(answer: true))
        };
        var exchange = new ProviderExchange().Events(step).Status(HttpStatusCode.ServiceUnavailable, count: 1 + ProviderModelClients.Retries).Events(answer);
        using var host = await ExecutionTestHost.StartAsync(fixture, models: null, http: new ProviderHttp(exchange));
        var connection = (await ExecutionTestHost.Invoke(host, new CreateAiProviderRequest
        {
            Name = "Provider", Settings = Settings(kind), Credential = new AiApiKeyCredentialInput { Key = "sk-test" }
        }, fixture.Authority)).Provider.ProviderConnectionId;
        var seeded = await AiTestData.SeedAsync(fixture, connection: connection, model: modelId);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        var requests = exchange.Requests;
        Assert.Equal(2 + 1 + ProviderModelClients.Retries, requests.Count);
        Assert.Single(requests.Skip(1).Select(x => x.Body).Distinct());
        Assert.All(requests, request => Assert.Equal(requests[0].Path, request.Path));
        if (reasoning is null) Assert.DoesNotContain("reasoning", requests[1].Body, StringComparison.Ordinal);
        else Assert.Contains(reasoning, requests[1].Body, StringComparison.Ordinal);

        await using var db = fixture.TenantDb();
        var stored = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 3), (stored.Outcome, stored.ModelCallsAdmitted));
        Assert.Equal([ModelCallState.Settled, ModelCallState.Interrupted, ModelCallState.Settled],
            await db.ModelCalls.OrderBy(x => x.AdmittedAt).Select(x => x.State).ToListAsync(Ct));
        Assert.Equal([AgentAttemptOutcome.Interrupted, AgentAttemptOutcome.Completed],
            await db.AgentInstanceAttempts.OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
        Assert.Equal(reasoning is null ? 0 : 1, await db.AgentTranscript.OfType<TranscriptReasoning>().CountAsync(Ct));
    }

    // The connection's credential authenticates in the HTTP pipeline; the SDKs never read their environment credentials.
    [Theory]
    [InlineData(AiProviderType.Anthropic, "x-api-key", "sk-test")]
    [InlineData(AiProviderType.OpenAi, "authorization", "Bearer sk-test")]
    [InlineData(AiProviderType.OpenAiCompatible, "authorization", "Bearer sk-test")]
    [InlineData(AiProviderType.Gemini, "x-goog-api-key", "sk-test")]
    public async Task Model_calls_authenticate_with_the_connection_credential_only(AiProviderType kind, string header, string value)
    {
        string[] variables = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "OPENAI_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY"];
        foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, "environment-secret");
        try
        {
            await using var fixture = await AccessTestData.AdministratorAsync();
            var exchange = new ProviderExchange().Events(kind switch
            {
                AiProviderType.Anthropic => ProviderStreams.Anthropic(answer: true),
                AiProviderType.OpenAi => ProviderStreams.Responses(answer: true),
                AiProviderType.Gemini => ProviderStreams.Gemini(answer: true),
                _ => ProviderStreams.ChatCompletions(answer: true)
            });
            using var host = await ExecutionTestHost.StartAsync(fixture, models: null, http: new ProviderHttp(exchange));
            var provider = (await ExecutionTestHost.Invoke(host, new CreateAiProviderRequest
                { Name = "Provider", Settings = Settings(kind), Credential = new AiApiKeyCredentialInput { Key = "sk-test" } }, fixture.Authority)).Provider;
            var seeded = await AiTestData.SeedAsync(fixture, connection: provider.ProviderConnectionId, model: "model-test");
            await ExecutionTestHost.UntilEndedAsync(fixture, (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value);

            var request = Assert.Single(exchange.Requests);
            Assert.Equal(value, request.Headers[header]);
            Assert.DoesNotContain(request.Headers.Values, x => x.Contains("environment-secret", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, null);
        }
    }

    // Bedrock model calls go to the Region's runtime route of the protocol: a Bedrock API key in x-api-key on the Anthropic route and as a
    // bearer token on the OpenAI route, an access key as a signature over the body sent; AWS environment credentials are never read.
    [Theory]
    [InlineData(AiProviderProtocol.AnthropicMessages, false, "/anthropic/v1/messages", "x-api-key", "bedrock-key")]
    [InlineData(AiProviderProtocol.OpenAiResponses, false, "/openai/v1/responses", "authorization", "Bearer bedrock-key")]
    [InlineData(AiProviderProtocol.ChatCompletions, false, "/openai/v1/chat/completions", "authorization", "Bearer bedrock-key")]
    [InlineData(AiProviderProtocol.AnthropicMessages, true, "/anthropic/v1/messages", "authorization", "AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/")]
    public async Task Bedrock_model_calls_use_the_runtime_route_and_credential_of_their_protocol(AiProviderProtocol protocol, bool accessKey, string path,
        string header, string value)
    {
        string[] variables = ["AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_BEARER_TOKEN_BEDROCK", "ANTHROPIC_API_KEY", "OPENAI_API_KEY"];
        foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, "environment-secret");
        try
        {
            await using var fixture = await AccessTestData.AdministratorAsync();
            var exchange = new ProviderExchange().Events(protocol switch
            {
                AiProviderProtocol.AnthropicMessages => ProviderStreams.Anthropic(answer: true),
                AiProviderProtocol.OpenAiResponses => ProviderStreams.Responses(answer: true),
                _ => ProviderStreams.ChatCompletions(answer: true)
            });
            using var host = await ExecutionTestHost.StartAsync(fixture, models: null, http: new ProviderHttp(exchange));
            AiProviderCredentialInput credential = accessKey
                ? new AiAwsAccessKeyCredentialInput { AccessKeyId = "AKIAIOSFODNN7EXAMPLE", SecretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY" }
                : new AiApiKeyCredentialInput { Key = "bedrock-key" };
            var provider = (await ExecutionTestHost.Invoke(host, new CreateAiProviderRequest
            {
                Name = "Bedrock", Settings = new BedrockConnectionSettings { Region = "us-west-2" }, Protocol = protocol, Credential = credential
            }, fixture.Authority)).Provider;
            var seeded = await AiTestData.SeedAsync(fixture, connection: provider.ProviderConnectionId, model: "us.model-test");
            await ExecutionTestHost.UntilEndedAsync(fixture, (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value);

            var request = Assert.Single(exchange.Requests);
            Assert.Equal(("bedrock-runtime.us-west-2.amazonaws.com", path), (request.Host, request.Path));
            Assert.StartsWith(value, request.Headers[header], StringComparison.Ordinal);
            Assert.DoesNotContain(request.Headers.Values, x => x.Contains("environment-secret", StringComparison.Ordinal));
            if (accessKey)
            {
                var time = DateTimeOffset.ParseExact(request.Headers["x-amz-date"], "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
                var expected = AwsSignatureV4.Sign(new()
                {
                    Method = "POST", Path = path, Headers = [new("host", request.Host)], PayloadHash = AwsSignatureV4.Hash(Encoding.UTF8.GetBytes(request.Body))
                }, "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-west-2", "bedrock", time);
                Assert.Equal(expected.Authorization, request.Headers["authorization"]);
            }
        }
        finally
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, null);
        }
    }

    // Foundry model calls go to the resource's host of the protocol: an API key in x-api-key on the Anthropic route and in api-key on the
    // OpenAI route, a service principal as an Entra ID access token requested with its client secret; Azure environment credentials are never read.
    [Theory]
    [InlineData(AiProviderProtocol.AnthropicMessages, false, "contoso-ai.services.ai.azure.com", "/anthropic/v1/messages", "x-api-key", "foundry-key")]
    [InlineData(AiProviderProtocol.OpenAiResponses, false, "contoso-ai.openai.azure.com", "/openai/v1/responses", "api-key", "foundry-key")]
    [InlineData(AiProviderProtocol.ChatCompletions, true, "contoso-ai.openai.azure.com", "/openai/v1/chat/completions", "authorization", "Bearer entra-token")]
    [InlineData(AiProviderProtocol.AnthropicMessages, true, "contoso-ai.services.ai.azure.com", "/anthropic/v1/messages", "authorization", "Bearer entra-token")]
    public async Task Foundry_model_calls_use_the_resource_host_and_credential_of_their_protocol(AiProviderProtocol protocol, bool principal, string host,
        string path, string header, string value)
    {
        string[] variables = ["AZURE_CLIENT_ID", "AZURE_TENANT_ID", "AZURE_CLIENT_SECRET", "AZURE_OPENAI_API_KEY", "ANTHROPIC_API_KEY", "OPENAI_API_KEY"];
        foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, "environment-secret");
        try
        {
            await using var fixture = await AccessTestData.AdministratorAsync();
            var exchange = new ProviderExchange();
            if (principal) exchange.Json("""{"token_type":"Bearer","expires_in":3599,"access_token":"entra-token"}""");
            exchange.Events(protocol switch
            {
                AiProviderProtocol.AnthropicMessages => ProviderStreams.Anthropic(answer: true),
                AiProviderProtocol.OpenAiResponses => ProviderStreams.Responses(answer: true),
                _ => ProviderStreams.ChatCompletions(answer: true)
            });
            using var started = await ExecutionTestHost.StartAsync(fixture, models: null, http: new ProviderHttp(exchange));
            AiProviderCredentialInput credential = principal
                ? new AiAzureServicePrincipalCredentialInput
                {
                    TenantId = "11111111-2222-3333-4444-555555555555", ClientId = "66666666-7777-8888-9999-000000000000", ClientSecret = "client~secret.value"
                }
                : new AiApiKeyCredentialInput { Key = "foundry-key" };
            var provider = (await ExecutionTestHost.Invoke(started, new CreateAiProviderRequest
            {
                Name = "Foundry", Settings = new FoundryConnectionSettings { Resource = "contoso-ai" }, Protocol = protocol, Credential = credential
            }, fixture.Authority)).Provider;
            var seeded = await AiTestData.SeedAsync(fixture, connection: provider.ProviderConnectionId, model: "my-deployment");
            await ExecutionTestHost.UntilEndedAsync(fixture, (await ExecutionTestHost.StartRunAsync(started, fixture, seeded.Profile)).RunId!.Value);

            var requests = exchange.Requests;
            var call = requests[^1];
            Assert.Equal((host, path), (call.Host, call.Path));
            Assert.Equal(value, call.Headers[header]);
            Assert.Equal("my-deployment", call.Json["model"]!.GetValue<string>());
            Assert.DoesNotContain(call.Headers.Keys, x => x is "x-api-key" or "api-key" && x != header);
            Assert.DoesNotContain(requests.SelectMany(x => x.Headers.Values.Append(x.Body)), x => x.Contains("environment-secret", StringComparison.Ordinal));
            if (principal)
            {
                var token = requests[0];
                Assert.Equal(("login.microsoftonline.com", "/11111111-2222-3333-4444-555555555555/oauth2/v2.0/token"), (token.Host, token.Path));
                Assert.Equal("grant_type=client_credentials&client_id=66666666-7777-8888-9999-000000000000&client_secret=client~secret.value"
                    + "&scope=https%3A%2F%2Fai.azure.com%2F.default", token.Body);
            }
            Assert.Equal(principal ? 2 : 1, requests.Count);
        }
        finally
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, null);
        }
    }

    // Gemini calls stream generateContent from the Gemini API with the key in x-goog-api-key. A function call's thought signature returns on
    // that call and its result is a function response named after it; thoughts count as output and cached content as cache reads.
    [Fact]
    public async Task Gemini_model_calls_return_thought_signatures_on_their_parts()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var exchange = new ProviderExchange().Events(ProviderStreams.Gemini()).Events(ProviderStreams.Gemini(answer: true));
        using var host = await ExecutionTestHost.StartAsync(fixture, models: null, http: new ProviderHttp(exchange));
        var provider = (await ExecutionTestHost.Invoke(host, new CreateAiProviderRequest
        {
            Name = "Gemini", Settings = new GeminiConnectionSettings(), Credential = new AiApiKeyCredentialInput { Key = "gemini-key" }
        }, fixture.Authority)).Provider;
        var seeded = await AiTestData.SeedAsync(fixture, connection: provider.ProviderConnectionId, model: "gemini-3-pro");
        await ExecutionTestHost.UntilEndedAsync(fixture, (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value);

        var requests = exchange.Requests;
        Assert.Equal(2, requests.Count);
        Assert.All(requests, request => Assert.Equal(("generativelanguage.googleapis.com", "/v1beta/models/gemini-3-pro:streamGenerateContent", "gemini-key"),
            (request.Host, request.Path, request.Headers["x-goog-api-key"])));
        var second = requests[1].Json;
        var contents = second["contents"]!.AsArray();
        Assert.Equal(["user", "model", "user"], contents.Select(x => x!["role"]!.GetValue<string>()));
        var step = contents[1]!["parts"]!.AsArray();
        Assert.Equal("Looking.", step[0]!["text"]!.GetValue<string>());
        var call = step[1]!["functionCall"]!;
        Assert.Equal(("search_code", "index", "sig-1"),
            (call["name"]!.GetValue<string>(), call["args"]!["query"]!.GetValue<string>(), step[1]!["thoughtSignature"]!.GetValue<string>()));
        Assert.Equal(2, step.Count);
        var result = contents[2]!["parts"]![0]!["functionResponse"]!;
        Assert.Equal((call["id"]!.GetValue<string>(), "search_code"), (result["id"]!.GetValue<string>(), result["name"]!.GetValue<string>()));
        Assert.NotNull(result["response"]!["output"]);
        Assert.NotEmpty(second["systemInstruction"]!["parts"]!.AsArray());
        Assert.Contains(second["tools"]![0]!["functionDeclarations"]!.AsArray(), x => x!["name"]!.GetValue<string>() == "search_code");
        Assert.Equal("AUTO", second["toolConfig"]!["functionCallingConfig"]!["mode"]!.GetValue<string>());
        Assert.Equal(8_192, second["generationConfig"]!["maxOutputTokens"]!.GetValue<int>());

        await using var db = fixture.TenantDb();
        var usage = await db.ModelCalls.OrderBy(x => x.AdmittedAt).Select(x => new { x.InputTokens, x.CacheReadTokens, x.OutputTokens, x.ReasoningTokens }).FirstAsync(Ct);
        Assert.Equal(new { InputTokens = (long?)100, CacheReadTokens = (long?)50, OutputTokens = (long?)30, ReasoningTokens = (long?)10 }, usage);
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
    }

    // Vertex AI calls go to the location's host, or the global one, under the project and location, with a Google access token requested
    // with the service account key's signed JWT. Claude calls name the model in the path and the API version in the body; Google
    // environment credentials are never read.
    [Theory]
    [InlineData(AiProviderProtocol.Gemini, "us-central1", "us-central1-aiplatform.googleapis.com",
        "/v1/projects/my-project/locations/us-central1/publishers/google/models/gemini-3-pro:streamGenerateContent", "gemini-3-pro")]
    [InlineData(AiProviderProtocol.AnthropicMessages, "global", "aiplatform.googleapis.com",
        "/v1/projects/my-project/locations/global/publishers/anthropic/models/claude-sonnet-4-5@20250929:streamRawPredict", "claude-sonnet-4-5@20250929")]
    public async Task Vertex_model_calls_use_the_location_host_and_a_service_account_token(AiProviderProtocol protocol, string location, string host,
        string path, string model)
    {
        string[] variables = ["GOOGLE_APPLICATION_CREDENTIALS", "GOOGLE_CLOUD_PROJECT", "GOOGLE_API_KEY", "GEMINI_API_KEY", "ANTHROPIC_API_KEY"];
        foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, "environment-secret");
        try
        {
            await using var fixture = await AccessTestData.AdministratorAsync();
            var exchange = new ProviderExchange().Json("""{"access_token":"google-token","expires_in":3599,"token_type":"Bearer"}""")
                .Events(protocol == AiProviderProtocol.Gemini ? ProviderStreams.Gemini(answer: true) : ProviderStreams.Anthropic(answer: true));
            using var started = await ExecutionTestHost.StartAsync(fixture, models: null, http: new ProviderHttp(exchange));
            using var rsa = RSA.Create(2048);
            var provider = (await ExecutionTestHost.Invoke(started, new CreateAiProviderRequest
            {
                Name = "Vertex", Settings = new VertexConnectionSettings { ProjectId = "my-project", Location = location }, Protocol = protocol,
                Credential = new AiGoogleServiceAccountKeyCredentialInput
                {
                    ClientEmail = "corfedo@my-project.iam.gserviceaccount.com", PrivateKeyId = "0123abcd", PrivateKey = rsa.ExportPkcs8PrivateKeyPem()
                }
            }, fixture.Authority)).Provider;
            var seeded = await AiTestData.SeedAsync(fixture, connection: provider.ProviderConnectionId, model: model);
            await ExecutionTestHost.UntilEndedAsync(fixture, (await ExecutionTestHost.StartRunAsync(started, fixture, seeded.Profile)).RunId!.Value);

            var requests = exchange.Requests;
            Assert.Equal(2, requests.Count);
            var token = requests[0];
            Assert.Equal(("oauth2.googleapis.com", "/token"), (token.Host, token.Path));
            Assert.StartsWith("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer&assertion=", token.Body, StringComparison.Ordinal);
            var call = requests[1];
            Assert.Equal((host, path, "Bearer google-token"), (call.Host, call.Path, call.Headers["authorization"]));
            if (protocol == AiProviderProtocol.AnthropicMessages)
            {
                Assert.Null(call.Json["model"]);
                Assert.Equal(("vertex-2023-10-16", true), (call.Json["anthropic_version"]!.GetValue<string>(), call.Json["stream"]!.GetValue<bool>()));
                Assert.DoesNotContain("anthropic-version", call.Headers.Keys);
            }
            Assert.DoesNotContain(requests.SelectMany(x => x.Headers.Values.Append(x.Body)), x => x.Contains("environment-secret", StringComparison.Ordinal));
            await using var db = fixture.TenantDb();
            Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        }
        finally
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, null);
        }
    }

    // A model runs with the limits entered on its connection under its exact ID; without them it gets replies of up to 8,192 tokens.
    [Theory]
    [InlineData(true, 2_000)]
    [InlineData(false, 8_192)]
    public async Task A_request_uses_the_entered_limits_of_its_model_else_the_defaults(bool entered, int maximumTokens)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var exchange = new ProviderExchange().Events(ProviderStreams.Anthropic(answer: true));
        using var host = await ExecutionTestHost.StartAsync(fixture, models: null, http: new ProviderHttp(exchange));
        var provider = (await ExecutionTestHost.Invoke(host, new CreateAiProviderRequest
            { Name = "Provider", Settings = new AnthropicConnectionSettings(),
                Credential = new AiApiKeyCredentialInput { Key = "sk-test" } }, fixture.Authority)).Provider;
        if (entered)
            await ExecutionTestHost.Invoke(host, new SetAiProviderModelLimitsRequest
            {
                ProviderConnectionId = provider.ProviderConnectionId, ExpectedRevision = provider.Revision,
                Limits = [new() { Model = "claude-haiku-5-5", ContextWindow = 200_000, MaximumOutputTokens = 2_000 },
                    new() { Model = "claude-sonnet-5-5", ContextWindow = 1_000_000, MaximumOutputTokens = 128_000 }]
            }, fixture.Authority);
        var seeded = await AiTestData.SeedAsync(fixture, connection: provider.ProviderConnectionId, model: "claude-haiku-5-5");
        await ExecutionTestHost.UntilEndedAsync(fixture, (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value);

        Assert.Equal(maximumTokens, (int?)Assert.Single(exchange.Requests).Json["max_tokens"]);
    }

    private static AiProviderConnectionSettings Settings(AiProviderType kind) => kind switch
    {
        AiProviderType.Anthropic => new AnthropicConnectionSettings(),
        AiProviderType.OpenAi => new OpenAiConnectionSettings(),
        AiProviderType.DeepSeek => new DeepSeekConnectionSettings(),
        AiProviderType.OpenRouter => new OpenRouterConnectionSettings(),
        AiProviderType.Gemini => new GeminiConnectionSettings(),
        _ => new OpenAiCompatibleConnectionSettings { BaseUrl = "https://llm.example.test/v1" }
    };
}
