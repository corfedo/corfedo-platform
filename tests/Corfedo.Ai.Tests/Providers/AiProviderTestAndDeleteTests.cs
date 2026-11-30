using Corfedo.Troupe.Testing;
using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Providers;

[Trait("Category", "Integration")]
public sealed class AiProviderTestAndDeleteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A successful test stores the listed models; a failed one keeps them, so they show as stale; a new key clears both.
    [Fact]
    public async Task Tests_record_the_outcome_and_keep_the_last_model_list()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var answer = (HttpStatusCode.OK, """{"data":[{"id":"claude-haiku-5-5"},{"id":"claude-opus-5-5"},{"id":"bad id"}],"has_more":false}""");
        var paths = new List<string>();
        using var host = await StartAsync(fixture, request =>
        {
            paths.Add(request.RequestUri!.PathAndQuery + " " + request.Headers.GetValues("x-api-key").Single());
            return answer;
        });
        var created = (await Invoke(host, new CreateAiProviderRequest { Name = "Anthropic", Settings = new AnthropicConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk-test" } }, fixture.Authority)).Provider;

        var passed = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = created.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal(["/v1/models?limit=1000 sk-test"], paths);
        Assert.Null(passed.LastTest!.Failure);
        Assert.Equal(["claude-haiku-5-5", "claude-opus-5-5"], passed.Models);
        Assert.Equal((created.Revision, false), (passed.Revision, passed.ModelsTruncated));

        answer = (HttpStatusCode.Unauthorized, """{"type":"error"}""");
        var failed = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = created.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal(AiProviderTestFailure.RejectedCredential, failed.LastTest!.Failure);
        Assert.Equal(passed.Models, failed.Models);
        Assert.True(failed.LastTest.TestedAt > failed.ModelsListedAt);

        var rekeyed = (await Invoke(host, new ChangeAiProviderRequest
        {
            ProviderConnectionId = created.ProviderConnectionId, Name = created.Name, Credential = new AiApiKeyCredentialInput { Key = "sk-other" }, Enabled = true,
            ExpectedRevision = failed.Revision
        }, fixture.Authority)).Provider;
        Assert.Null(rekeyed.LastTest);
        Assert.Empty(rekeyed.Models);
    }

    // A test whose connection changes while the provider answers saves nothing.
    [Fact]
    public async Task A_change_during_a_test_discards_its_result()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        IHost? running = null;
        AiProviderConnectionView? connection = null;
        using var host = await StartAsync(fixture, _ =>
        {
            Invoke(running!, new ChangeAiProviderRequest
            {
                ProviderConnectionId = connection!.ProviderConnectionId, Name = "Renamed", Enabled = true, ExpectedRevision = connection.Revision
            }, fixture.Authority).GetAwaiter().GetResult();
            return (HttpStatusCode.OK, """{"data":[{"id":"gpt-5"}]}""");
        });
        running = host;
        connection = (await Invoke(host, new CreateAiProviderRequest { Name = "OpenAI", Settings = new OpenAiConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority)).Provider;
        var error = await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new TestAiProviderRequest { ProviderConnectionId = connection.ProviderConnectionId }, fixture.Authority));
        Assert.Equal(FailureCode.RevisionChanged, error.Code);
        await using var db = fixture.TenantDb();
        var stored = await db.AiProviderConnections.SingleAsync(Ct);
        Assert.Equal("Renamed", stored.Name);
        Assert.Null(stored.LastTestedAt);
        Assert.Empty(stored.Models);
    }

    // OpenRouter lists models without a key, so its test also reads the key; a rejected key fails the test.
    [Fact]
    public async Task OpenRouter_tests_read_the_key()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var paths = new List<string>();
        using var host = await StartAsync(fixture, request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath + " " + request.Headers.Authorization);
            return request.RequestUri.AbsolutePath.EndsWith("/key", StringComparison.Ordinal)
                ? (HttpStatusCode.Unauthorized, "{}") : (HttpStatusCode.OK, """{"data":[{"id":"anthropic/claude-haiku-5-5"}]}""");
        });
        var created = (await Invoke(host, new CreateAiProviderRequest { Name = "OpenRouter", Settings = new OpenRouterConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk-or" } }, fixture.Authority)).Provider;
        var tested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = created.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal(["/api/v1/models Bearer sk-or", "/api/v1/key Bearer sk-or"], paths);
        Assert.Equal((AiProviderTestFailure.RejectedCredential, 0), (tested.LastTest!.Failure, tested.Models.Count));
    }

    // Bedrock lists the Region's on-demand text foundation models and active system inference profiles through its control plane, signed
    // with the access key: Claude models for an Anthropic Messages connection, the others for an OpenAI protocol.
    [Fact]
    public async Task Bedrock_tests_list_the_protocols_models_through_the_control_plane()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var requests = new List<string>();
        using var host = await StartAsync(fixture, request =>
        {
            requests.Add($"{request.RequestUri!.Host}{request.RequestUri.PathAndQuery} {request.Headers.Authorization?.Scheme} {request.Headers.Contains("x-amz-date")}");
            return request.RequestUri.AbsolutePath switch
            {
                "/foundation-models" => (HttpStatusCode.OK, """
                    {"modelSummaries":[{"modelId":"anthropic.claude-haiku-5-5","providerName":"Anthropic"},{"modelId":"openai.gpt-oss-120b-1:0","providerName":"OpenAI"}]}
                    """),
                _ when request.RequestUri.Query.Contains("nextToken", StringComparison.Ordinal) => (HttpStatusCode.OK, """
                    {"inferenceProfileSummaries":[{"inferenceProfileId":"global.openai.gpt-5.6-sol","status":"ACTIVE",
                     "models":[{"modelArn":"arn:aws:bedrock:us-east-1::foundation-model/openai.gpt-5.6-sol"}]}]}
                    """),
                _ => (HttpStatusCode.OK, """
                    {"inferenceProfileSummaries":[{"inferenceProfileId":"us.anthropic.claude-opus-5-5","status":"ACTIVE",
                     "models":[{"modelArn":"arn:aws:bedrock:us-east-1::foundation-model/anthropic.claude-opus-5-5"}]},
                     {"inferenceProfileId":"us.anthropic.claude-old","status":"INACTIVE","models":[{"modelArn":"arn:aws:bedrock:us-east-1::foundation-model/anthropic.claude-old"}]}],
                     "nextToken":"page 2"}
                    """)
            };
        });
        var claude = (await Invoke(host, new CreateAiProviderRequest { Name = "Bedrock Claude", Settings = new BedrockConnectionSettings { Region = "us-east-1" },
            Protocol = AiProviderProtocol.AnthropicMessages,
            Credential = new AiAwsAccessKeyCredentialInput { AccessKeyId = "AKIAIOSFODNN7EXAMPLE", SecretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY" } },
            fixture.Authority)).Provider;
        var gpt = (await Invoke(host, new CreateAiProviderRequest { Name = "Bedrock GPT", Settings = new BedrockConnectionSettings { Region = "us-east-1" },
            Protocol = AiProviderProtocol.OpenAiResponses, Credential = new AiApiKeyCredentialInput { Key = "bedrock-api-key" } }, fixture.Authority)).Provider;

        var claudeModels = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = claude.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal([
            "bedrock.us-east-1.amazonaws.com/foundation-models?byInferenceType=ON_DEMAND&byOutputModality=TEXT AWS4-HMAC-SHA256 True",
            "bedrock.us-east-1.amazonaws.com/inference-profiles?maxResults=1000&type=SYSTEM_DEFINED AWS4-HMAC-SHA256 True",
            "bedrock.us-east-1.amazonaws.com/inference-profiles?maxResults=1000&type=SYSTEM_DEFINED&nextToken=page%202 AWS4-HMAC-SHA256 True"], requests);
        Assert.Equal(["anthropic.claude-haiku-5-5", "us.anthropic.claude-opus-5-5"], claudeModels.Models);

        requests.Clear();
        var gptModels = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = gpt.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.All(requests, request => Assert.EndsWith(" Bearer False", request, StringComparison.Ordinal));
        Assert.Equal(["global.openai.gpt-5.6-sol", "openai.gpt-oss-120b-1:0"], gptModels.Models);
    }

    // Foundry's data plane lists base models rather than the deployments calls name, so a test checks the credential on /openai/v1/models and
    // keeps no model list. A service principal's token is requested once and reused; one Entra ID rejects is a rejected credential.
    [Fact]
    public async Task Foundry_tests_check_the_credential_and_list_no_models()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var requests = new List<string>();
        using var host = await StartAsync(fixture, request =>
        {
            var uri = request.RequestUri!;
            requests.Add($"{uri.Host}{uri.AbsolutePath} {request.Headers.Authorization} {string.Join(",", request.Headers.TryGetValues("api-key", out var key) ? key : [])}");
            if (uri.Host != "login.microsoftonline.com") return (HttpStatusCode.OK, """{"object":"list","data":[{"id":"gpt-5.5","object":"model"}]}""");
            return uri.AbsolutePath.StartsWith("/99999999-", StringComparison.Ordinal)
                ? (HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided."}""")
                : (HttpStatusCode.OK, """{"token_type":"Bearer","expires_in":3599,"access_token":"entra-token"}""");
        });
        AiAzureServicePrincipalCredentialInput Principal(string tenant) => new()
        {
            TenantId = tenant, ClientId = "66666666-7777-8888-9999-000000000000", ClientSecret = "client-secret"
        };
        var principal = (await Invoke(host, new CreateAiProviderRequest { Name = "Foundry", Settings = new FoundryConnectionSettings { Resource = "contoso-ai" },
            Protocol = AiProviderProtocol.OpenAiResponses, Credential = Principal("11111111-2222-3333-4444-555555555555") }, fixture.Authority)).Provider;
        var key = (await Invoke(host, new CreateAiProviderRequest { Name = "Foundry key", Settings = new FoundryConnectionSettings { Resource = "contoso-ai" },
            Protocol = AiProviderProtocol.AnthropicMessages, Credential = new AiApiKeyCredentialInput { Key = "foundry-key" } }, fixture.Authority)).Provider;
        var rejected = (await Invoke(host, new CreateAiProviderRequest { Name = "Foundry rejected", Settings = new FoundryConnectionSettings { Resource = "contoso-ai" },
            Protocol = AiProviderProtocol.OpenAiResponses, Credential = Principal("99999999-2222-3333-4444-555555555555") }, fixture.Authority)).Provider;

        await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = principal.ProviderConnectionId }, fixture.Authority);
        var tested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = principal.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal((null, 0, null), (tested.LastTest!.Failure, tested.Models.Count, tested.ModelsListedAt));
        var keyTested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = key.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal((null, 0), (keyTested.LastTest!.Failure, keyTested.Models.Count));
        var rejectedTested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = rejected.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal(AiProviderTestFailure.RejectedCredential, rejectedTested.LastTest!.Failure);
        Assert.Equal([
            "login.microsoftonline.com/11111111-2222-3333-4444-555555555555/oauth2/v2.0/token  ",
            "contoso-ai.openai.azure.com/openai/v1/models Bearer entra-token ",
            "contoso-ai.openai.azure.com/openai/v1/models Bearer entra-token ",
            "contoso-ai.openai.azure.com/openai/v1/models  foundry-key",
            "login.microsoftonline.com/99999999-2222-3333-4444-555555555555/oauth2/v2.0/token  "], requests);
    }

    // The Gemini API lists models page by page under /v1beta/models; models without generateContent are skipped and the "models/" prefix is
    // removed. Google answers an invalid key with 400 API_KEY_INVALID, which is a rejected credential.
    [Fact]
    public async Task Gemini_tests_list_generate_content_models_and_reject_invalid_keys()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var requests = new List<string>();
        using var host = await StartAsync(fixture, request =>
        {
            var uri = request.RequestUri!;
            var key = string.Join(",", request.Headers.GetValues("x-goog-api-key"));
            requests.Add($"{uri.Host}{uri.PathAndQuery} {key}");
            if (key == "invalid-key")
                return (HttpStatusCode.BadRequest, """{"error":{"code":400,"message":"API key not valid.","status":"INVALID_ARGUMENT","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"API_KEY_INVALID","domain":"googleapis.com"}]}}""");
            return uri.Query.Contains("pageToken", StringComparison.Ordinal)
                ? (HttpStatusCode.OK, """{"models":[{"name":"models/gemini-3-pro","supportedGenerationMethods":["generateContent","countTokens"]}]}""")
                : (HttpStatusCode.OK, """{"models":[{"name":"models/gemini-3-flash","supportedGenerationMethods":["generateContent"]},{"name":"models/text-embedding-005","supportedGenerationMethods":["embedContent"]}],"nextPageToken":"page 2"}""");
        });
        var listed = (await Invoke(host, new CreateAiProviderRequest { Name = "Gemini", Settings = new GeminiConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "gemini-key" } }, fixture.Authority)).Provider;
        var invalid = (await Invoke(host, new CreateAiProviderRequest { Name = "Gemini invalid", Settings = new GeminiConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "invalid-key" } }, fixture.Authority)).Provider;

        var tested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = listed.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Null(tested.LastTest!.Failure);
        Assert.Equal(["gemini-3-flash", "gemini-3-pro"], tested.Models);
        var rejected = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = invalid.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal(AiProviderTestFailure.RejectedCredential, rejected.LastTest!.Failure);
        Assert.Equal([
            "generativelanguage.googleapis.com/v1beta/models?pageSize=1000 gemini-key",
            "generativelanguage.googleapis.com/v1beta/models?pageSize=1000&pageToken=page%202 gemini-key",
            "generativelanguage.googleapis.com/v1beta/models?pageSize=1000 invalid-key"], requests);
    }

    // Vertex AI lists no models a project may call, so a test lists the project's endpoints in the location with a Google access token and keeps no
    // model list. The token is requested once and reused; a key Google rejects and a project that refuses the account are rejected credentials.
    [Fact]
    public async Task Vertex_tests_check_the_project_and_list_no_models()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var requests = new List<string>();
        using var host = await StartAsync(fixture, request =>
        {
            var uri = request.RequestUri!;
            requests.Add($"{uri.Host}{uri.PathAndQuery} {request.Headers.Authorization}");
            if (uri.Host == "oauth2.googleapis.com")
            {
                var assertion = WebUtility.UrlDecode(request.Content!.ReadAsStringAsync().Result.Split("assertion=")[1]);
                return Encoding.UTF8.GetString(Base64Url.DecodeFromChars(assertion.Split('.')[0])).Contains("\"kid\":\"revoked\"", StringComparison.Ordinal)
                    ? (HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""")
                    : (HttpStatusCode.OK, """{"access_token":"google-token","expires_in":3599,"token_type":"Bearer"}""");
            }
            return uri.AbsolutePath.Contains("/other-project/", StringComparison.Ordinal)
                ? (HttpStatusCode.Forbidden, """{"error":{"code":403,"message":"Permission 'aiplatform.endpoints.list' denied.","status":"PERMISSION_DENIED"}}""")
                : (HttpStatusCode.OK, "{}");
        });
        using var rsa = RSA.Create(2048);
        async Task<AiProviderConnectionView> Create(string project, string keyId) => (await Invoke(host, new CreateAiProviderRequest
        {
            Name = $"Vertex {project} {keyId}", Settings = new VertexConnectionSettings { ProjectId = project, Location = "us-central1" }, Protocol = AiProviderProtocol.Gemini,
            Credential = new AiGoogleServiceAccountKeyCredentialInput
            {
                ClientEmail = "corfedo@my-project.iam.gserviceaccount.com", PrivateKeyId = keyId, PrivateKey = rsa.ExportPkcs8PrivateKeyPem()
            }
        }, fixture.Authority)).Provider;
        var listed = await Create("my-project", "current");
        var refused = await Create("other-project", "current");
        var invalid = await Create("my-project", "revoked");

        await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = listed.ProviderConnectionId }, fixture.Authority);
        var tested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = listed.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal((null, 0, null), (tested.LastTest!.Failure, tested.Models.Count, tested.ModelsListedAt));
        var refusedTested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = refused.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal(AiProviderTestFailure.RejectedCredential, refusedTested.LastTest!.Failure);
        var invalidTested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = invalid.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal(AiProviderTestFailure.RejectedCredential, invalidTested.LastTest!.Failure);
        Assert.Equal([
            "oauth2.googleapis.com/token ",
            "us-central1-aiplatform.googleapis.com/v1/projects/my-project/locations/us-central1/endpoints?pageSize=1 Bearer google-token",
            "us-central1-aiplatform.googleapis.com/v1/projects/my-project/locations/us-central1/endpoints?pageSize=1 Bearer google-token",
            "oauth2.googleapis.com/token ",
            "us-central1-aiplatform.googleapis.com/v1/projects/other-project/locations/us-central1/endpoints?pageSize=1 Bearer google-token",
            "oauth2.googleapis.com/token "], requests);
    }

    // A connection that closes while the model list is read is a failed test, not a failed operation.
    [Fact]
    public async Task A_connection_closed_during_the_listing_is_unreachable()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture, _ => (HttpStatusCode.OK, null));
        var created = (await Invoke(host, new CreateAiProviderRequest { Name = "OpenAI", Settings = new OpenAiConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority)).Provider;
        var tested = (await Invoke(host, new TestAiProviderRequest { ProviderConnectionId = created.ProviderConnectionId }, fixture.Authority)).Provider;
        Assert.Equal(AiProviderTestFailure.Unreachable, tested.LastTest!.Failure);
    }

    // Delete is refused while a profile's current version or an unfinished run uses the connection, including a run on an older version.
    // Deleting removes the key, prices and model limits and frees the name.
    [Fact]
    public async Task Deletion_waits_for_profiles_and_unfinished_runs()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture, _ => (HttpStatusCode.OK, "{}"));
        var first = (await Invoke(host, new CreateAiProviderRequest { Name = "First", Settings = new AnthropicConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk-1" } }, fixture.Authority)).Provider;
        var second = (await Invoke(host, new CreateAiProviderRequest { Name = "Second", Settings = new AnthropicConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk-2" } }, fixture.Authority)).Provider;
        first = (await Invoke(host, new SetAiProviderPricesRequest
        {
            ProviderConnectionId = first.ProviderConnectionId, ExpectedRevision = first.Revision,
            Prices = [new() { Model = "claude-haiku-5-5", Tiers = [new() { FromInputTokens = 0, InputPerMillion = 1m, OutputPerMillion = 5m }] }]
        }, fixture.Authority)).Provider;
        first = (await Invoke(host, new SetAiProviderModelLimitsRequest
        {
            ProviderConnectionId = first.ProviderConnectionId, ExpectedRevision = first.Revision,
            Limits = [new() { Model = "claude-haiku-5-5", ContextWindow = 1_000_000, MaximumOutputTokens = 128_000, StructuredOutput = true }]
        }, fixture.Authority)).Provider;
        var settings = new AiProfileSettings { ProviderConnectionId = first.ProviderConnectionId, Model = "claude-haiku-5-5", Tools = [] };
        var profile = (await Invoke(host, new CreateAiProfileRequest { Name = "Helper", Availability = AiProfileAvailability.AllMembers, Settings = settings },
            fixture.Authority)).Profile;
        var delete = new DeleteAiProviderRequest { ProviderConnectionId = first.ProviderConnectionId, ExpectedRevision = first.Revision };
        var used = await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, delete, fixture.Authority));
        Assert.Equal(FailureCode.Conflict, used.Code);
        Assert.Contains("Helper", used.Message, StringComparison.Ordinal);

        await Invoke(host, new StartAgentRunRequest { ClientMessageId = Guid.NewGuid(), Text = "Where?", ProfileId = profile.ProfileId }, fixture.Authority);
        await Invoke(host, new UpdateAiProfileRequest
        {
            ProfileId = profile.ProfileId, Name = profile.Name, Settings = settings with { ProviderConnectionId = second.ProviderConnectionId },
            Availability = profile.Availability, ExpectedRevision = profile.Revision
        }, fixture.Authority);
        var running = await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, delete, fixture.Authority));
        Assert.Equal(FailureCode.Conflict, running.Code);
        Assert.Contains("Runs", running.Message, StringComparison.Ordinal);

        await using (var db = fixture.TenantDb())
            await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, Corfedo.Data.Entities.Ai.AgentRunOutcome.Completed)
                .SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
        await Invoke(host, delete, fixture.Authority);
        Assert.Equal(["Second"], (await Invoke(host, new ListAiProvidersRequest(), fixture.Authority)).Providers.Select(x => x.Name));
        await using (var db = fixture.TenantDb())
        {
            var deleted = await db.AiProviderConnections.SingleAsync(x => x.ProviderConnectionId == first.ProviderConnectionId, Ct);
            Assert.True(deleted.IsDeleted);
            Assert.Null(deleted.CredentialRef);
            Assert.Equal(0, await db.AiModelPrices.CountAsync(Ct));
            Assert.Equal(0, await db.AiModelLimits.CountAsync(Ct));
            Assert.Equal(1, await db.SecretEnvelopes.CountAsync(Ct));
            Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.Action == "ai.provider.deleted", Ct));
        }
        await Invoke(host, new CreateAiProviderRequest { Name = "First", Settings = new AnthropicConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk-3" } }, fixture.Authority);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, delete with { ExpectedRevision = first.Revision + 1 },
            fixture.Authority))).Code);
    }

    private static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, Func<HttpRequestMessage, (HttpStatusCode Status, string? Body)> provider)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.GatewayAndAiApi,
            overrides: builder => builder.ReplaceForTest<ProviderHttp>(ProfileHost.Owner, ServiceDescriptor.Singleton(new ProviderHttp(new ProviderStub(provider)))));
        await host.StartAsync(Ct);
        return host;
    }

    // A null body is a response whose connection closes while it is read.
    private sealed class ProviderStub(Func<HttpRequestMessage, (HttpStatusCode Status, string? Body)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = body is null ? new StreamContent(new ClosedStream()) : new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class ClosedStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("The connection was closed.");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("The connection was closed.");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            throw new IOException("The connection was closed.");
    }
}
