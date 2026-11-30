using System.Security.Cryptography;
using Corfedo.Ai.Providers;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Testing.Audit;

namespace Corfedo.Ai.Tests.Providers;

[Trait("Category", "Integration")]
public sealed class AiProviderOperationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The key is stored only as a tenant secret envelope; replacing it removes the old envelope in the same transaction.
    [Fact]
    public async Task Provider_keys_are_envelopes_that_a_change_replaces_and_audit_never_carries()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var created = (await Invoke(host, new CreateAiProviderRequest { Name = "Anthropic", Settings = new AnthropicConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk-first" } }, fixture.Authority)).Provider;
        Guid? first;
        await using (var db = fixture.TenantDb()) first = (await db.AiProviderConnections.SingleAsync(Ct)).CredentialRef;
        var changed = (await Invoke(host, new ChangeAiProviderRequest
        {
            ProviderConnectionId = created.ProviderConnectionId, Name = "Anthropic main", Credential = new AiApiKeyCredentialInput { Key = "sk-second" },
            Enabled = false, ExpectedRevision = created.Revision
        }, fixture.Authority)).Provider;
        Assert.Equal(("Anthropic main", false, created.Revision + 1), (changed.Name, changed.Enabled, changed.Revision));
        var enabled = (await Invoke(host, new ChangeAiProviderRequest
            { ProviderConnectionId = created.ProviderConnectionId, Name = "Anthropic main", Enabled = true, ExpectedRevision = changed.Revision }, fixture.Authority)).Provider;
        await Invoke(host, new ChangeAiProviderRequest
            { ProviderConnectionId = created.ProviderConnectionId, Name = "Anthropic", Enabled = true, ExpectedRevision = enabled.Revision }, fixture.Authority);

        await using var check = fixture.TenantDb();
        var connection = await check.AiProviderConnections.SingleAsync(Ct);
        Assert.NotEqual(first, connection.CredentialRef);
        Assert.Equal([connection.CredentialRef!.Value], await check.SecretEnvelopes.Select(x => x.SecretId).ToArrayAsync(Ct));
        var audit = await check.AuditEvents.OrderBy(x => x.CreatedAt).ToArrayAsync(Ct);
        Assert.Equal([
                ("ai.provider.created", null),
                ("ai.provider.disabled", """{"credentialReplaced":true,"name":{"from":"Anthropic","to":"Anthropic main"},"settingsChanged":false}"""),
                ("ai.provider.enabled", """{"credentialReplaced":false,"settingsChanged":false}"""),
                ("ai.provider.changed", """{"credentialReplaced":false,"name":{"from":"Anthropic main","to":"Anthropic"},"settingsChanged":false}""")],
            audit.Select(x => (x.Action, AuditJson.Canonical(x.Detail))));
        Assert.DoesNotContain(audit, x => (x.Detail ?? "").Contains("sk-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Names_are_unique_and_other_tenants_connections_are_not_found()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var create = new CreateAiProviderRequest { Name = "Anthropic", Settings = new AnthropicConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk" } };
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            try { await Invoke(host, create, fixture.Authority); return "created"; }
            catch (OperationFailure error) { return error.Code.PublicName(); }
        }, Ct)));
        Assert.Equal(["already_exists", "already_exists", "created"], outcomes.Order(StringComparer.Ordinal));
        var foreign = fixture.Authority with { TenantId = fixture.OtherTenant };
        await using (var db = fixture.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.OtherTenant && x.ActorId == fixture.Actor, Ct)).Role =
                Corfedo.Data.Entities.Identity.MembershipRole.Administrator;
            await db.SaveChangesAsync(Ct);
        }
        var other = (await Invoke(host, create, foreign)).Provider;
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new SetAiProviderPricesRequest
            { ProviderConnectionId = other.ProviderConnectionId, Prices = [], ExpectedRevision = other.Revision }, fixture.Authority))).Code);
    }

    [Fact]
    public async Task Prices_are_replaced_as_a_schedule_and_audited()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var created = (await Invoke(host, new CreateAiProviderRequest { Name = "OpenAI", Settings = new OpenAiConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority)).Provider;
        var tiers = new AiModelPriceTier[] { new() { FromInputTokens = 0, InputPerMillion = 1m, OutputPerMillion = 4m },
            new() { FromInputTokens = 200_000, InputPerMillion = 2m, OutputPerMillion = 8m } };
        var priced = (await Invoke(host, new SetAiProviderPricesRequest
        {
            ProviderConnectionId = created.ProviderConnectionId, Prices = [new() { Model = "gpt-5", Tiers = tiers }], ExpectedRevision = created.Revision
        }, fixture.Authority)).Provider;
        Assert.Equal([0L, 200_000L], Assert.Single(priced.Prices).Tiers.Select(x => x.FromInputTokens));
        var repriced = (await Invoke(host, new SetAiProviderPricesRequest
        {
            ProviderConnectionId = created.ProviderConnectionId, Prices = [new() { Model = "gpt-5", Tiers = tiers[..1] }, new() { Model = "gpt-5-mini", Tiers = tiers[..1] }],
            ExpectedRevision = priced.Revision
        }, fixture.Authority)).Provider;
        var cleared = (await Invoke(host, new SetAiProviderPricesRequest
            { ProviderConnectionId = created.ProviderConnectionId, Prices = [], ExpectedRevision = repriced.Revision }, fixture.Authority)).Provider;
        Assert.Empty(cleared.Prices);
        await using var check = fixture.TenantDb();
        Assert.Equal(0, await check.AiModelPrices.CountAsync(Ct));
        Assert.Equal([
                """{"modelsAdded":1,"modelsChanged":0,"modelsRemoved":0}""", """{"modelsAdded":1,"modelsChanged":1,"modelsRemoved":0}""",
                """{"modelsAdded":0,"modelsChanged":0,"modelsRemoved":2}"""],
            (await check.AuditEvents.Where(x => x.Action == "ai.provider.prices.changed").OrderBy(x => x.CreatedAt).Select(x => x.Detail).ToArrayAsync(Ct))
                .Select(AuditJson.Canonical));
    }

    // Limits replace the connection's set under its revision; a reply must be shorter than the context window.
    [Fact]
    public async Task Model_limits_are_replaced_under_the_revision_and_audited()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var created = (await Invoke(host, new CreateAiProviderRequest { Name = "OpenRouter", Settings = new OpenRouterConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority)).Provider;
        var limits = new AiModelLimits { Model = "anthropic/claude-haiku-5-5", ContextWindow = 1_000_000, MaximumOutputTokens = 128_000, StructuredOutput = true };
        var request = new SetAiProviderModelLimitsRequest { ProviderConnectionId = created.ProviderConnectionId, Limits = [limits], ExpectedRevision = created.Revision };
        foreach (var invalid in new[] { limits with { MaximumOutputTokens = 1_000_000 }, limits with { ContextWindow = 999 }, limits with { Model = "two words" } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, request with { Limits = [invalid] },
                fixture.Authority))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, request with { Limits = [limits, limits] },
            fixture.Authority))).Code);

        var set = (await Invoke(host, request, fixture.Authority)).Provider;
        Assert.Equal([limits], set.Limits);
        Assert.Equal(created.Revision + 1, set.Revision);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, request, fixture.Authority))).Code);
        Assert.Equal([limits], Assert.Single((await Invoke(host, new ListAiProvidersRequest(), fixture.Authority)).Providers).Limits);
        var cleared = (await Invoke(host, request with { Limits = [], ExpectedRevision = set.Revision }, fixture.Authority)).Provider;
        Assert.Empty(cleared.Limits);
        await using var check = fixture.TenantDb();
        Assert.Equal(0, await check.AiModelLimits.CountAsync(Ct));
        Assert.Equal(["""{"modelsAdded":1,"modelsChanged":0,"modelsRemoved":0}""", """{"modelsAdded":0,"modelsChanged":0,"modelsRemoved":1}"""],
            (await check.AuditEvents.Where(x => x.Action == "ai.provider.model_limits.changed").OrderBy(x => x.CreatedAt).Select(x => x.Detail).ToArrayAsync(Ct))
                .Select(AuditJson.Canonical));
    }

    // The stored key is only sent to the endpoint it was entered for.
    [Fact]
    public async Task Changing_the_base_url_requires_the_key()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var created = (await Invoke(host, new CreateAiProviderRequest
            { Name = "Gateway", Settings = new OpenAiCompatibleConnectionSettings { BaseUrl = "https://llm.example.com/v1" },
                Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority)).Provider;
        var change = new ChangeAiProviderRequest
        {
            ProviderConnectionId = created.ProviderConnectionId, Name = created.Name,
            Settings = new OpenAiCompatibleConnectionSettings { BaseUrl = "https://other.example.com/v1" }, Enabled = true,
            ExpectedRevision = created.Revision
        };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, change, fixture.Authority))).Code);
        var changed = (await Invoke(host, change with { Credential = new AiApiKeyCredentialInput { Key = "sk-other" } }, fixture.Authority)).Provider;
        Assert.Equal(new OpenAiCompatibleConnectionSettings { BaseUrl = "https://other.example.com/v1" }, changed.Settings);
    }

    // A Bedrock connection names its protocol and Region. A new Region needs a new credential, which may be of another kind the service accepts;
    // services without AWS signing do not accept an access key.
    [Fact]
    public async Task Bedrock_connections_choose_a_protocol_and_change_Region_with_a_credential_of_either_kind()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var accessKey = new AiAwsAccessKeyCredentialInput { AccessKeyId = "AKIAIOSFODNN7EXAMPLE", SecretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY" };
        var create = new CreateAiProviderRequest { Name = "Bedrock", Settings = new BedrockConnectionSettings { Region = "us-east-1" }, Credential = accessKey };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, create, fixture.Authority))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new CreateAiProviderRequest
            { Name = "Anthropic", Settings = new AnthropicConnectionSettings(), Credential = accessKey }, fixture.Authority))).Code);
        foreach (var region in new[] { "us-east", "cn-north-1", "US-EAST-1", "eusc-de-east-1" })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => new BedrockConnectionSettings { Region = region }.Validate()).Code);
        new BedrockConnectionSettings { Region = "us-gov-west-1" }.Validate();

        var created = (await Invoke(host, create with { Protocol = AiProviderProtocol.AnthropicMessages }, fixture.Authority)).Provider;
        Assert.Equal((AiProviderProtocol.AnthropicMessages, AiProviderCredentialType.AwsAccessKey), (created.Protocol, created.CredentialType));
        var change = new ChangeAiProviderRequest
        {
            ProviderConnectionId = created.ProviderConnectionId, Name = created.Name, Settings = new BedrockConnectionSettings { Region = "eu-central-1" },
            Enabled = true, ExpectedRevision = created.Revision
        };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, change, fixture.Authority))).Code);
        var changed = (await Invoke(host, change with { Credential = new AiApiKeyCredentialInput { Key = "bedrock-api-key" } }, fixture.Authority)).Provider;
        Assert.Equal((new BedrockConnectionSettings { Region = "eu-central-1" }, AiProviderCredentialType.ApiKey, AiProviderProtocol.AnthropicMessages),
            ((BedrockConnectionSettings)changed.Settings, changed.CredentialType, changed.Protocol));

        await using var db = fixture.TenantDb();
        var stored = await db.AiProviderConnections.SingleAsync(Ct);
        Assert.Equal((Corfedo.Data.Entities.Ai.AiProviderKind.Bedrock, Corfedo.Data.Entities.Ai.AiProviderCredentialKind.ApiKey), (stored.Kind, stored.CredentialKind));
        Assert.Equal("ai.provider.api-key", (await db.SecretEnvelopes.SingleAsync(Ct)).Purpose);
    }

    // A Foundry connection names an Azure resource and accepts an API key or a service principal of GUID IDs; other services do not accept a
    // service principal.
    [Fact]
    public async Task Foundry_connections_name_a_resource_and_accept_a_service_principal()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var principal = new AiAzureServicePrincipalCredentialInput
        {
            TenantId = "11111111-2222-3333-4444-555555555555", ClientId = "66666666-7777-8888-9999-000000000000", ClientSecret = "client-secret"
        };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new CreateAiProviderRequest
            { Name = "Bedrock", Settings = new BedrockConnectionSettings { Region = "us-east-1" }, Protocol = AiProviderProtocol.AnthropicMessages, Credential = principal },
            fixture.Authority))).Code);
        foreach (var resource in new[] { "a", "Contoso", "-contoso", "contoso-", "contoso.openai.azure.com", new string('a', 65) })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => new FoundryConnectionSettings { Resource = resource }.Validate()).Code);
        foreach (var invalid in new[] { principal with { TenantId = "contoso.onmicrosoft.com" }, principal with { ClientId = "client" }, principal with { ClientSecret = "short" } })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(invalid.Validate).Code);

        var created = (await Invoke(host, new CreateAiProviderRequest { Name = "Foundry", Settings = new FoundryConnectionSettings { Resource = "contoso-ai" },
            Protocol = AiProviderProtocol.ChatCompletions, Credential = principal }, fixture.Authority)).Provider;
        Assert.Equal((new FoundryConnectionSettings { Resource = "contoso-ai" }, AiProviderProtocol.ChatCompletions, AiProviderCredentialType.AzureServicePrincipal),
            ((FoundryConnectionSettings)created.Settings, created.Protocol, created.CredentialType));
        await using var db = fixture.TenantDb();
        Assert.Equal("ai.provider.azure-service-principal", (await db.SecretEnvelopes.SingleAsync(Ct)).Purpose);
    }

    // A Gemini API connection has a fixed endpoint and its one protocol, and accepts only an API key.
    [Fact]
    public async Task Gemini_connections_take_an_api_key_and_imply_their_protocol()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new CreateAiProviderRequest
        {
            Name = "Gemini", Settings = new GeminiConnectionSettings(), Protocol = AiProviderProtocol.ChatCompletions, Credential = new AiApiKeyCredentialInput { Key = "gemini-key" }
        }, fixture.Authority))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new CreateAiProviderRequest
        {
            Name = "Gemini", Settings = new GeminiConnectionSettings(), Credential = new AiAwsAccessKeyCredentialInput
            {
                AccessKeyId = "AKIAIOSFODNN7EXAMPLE", SecretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"
            }
        }, fixture.Authority))).Code);

        var created = (await Invoke(host, new CreateAiProviderRequest
        {
            Name = "Gemini", Settings = new GeminiConnectionSettings(), Credential = new AiApiKeyCredentialInput { Key = "gemini-key" }
        }, fixture.Authority)).Provider;
        Assert.Equal((AiProviderType.Gemini, AiProviderProtocol.Gemini, AiProviderCredentialType.ApiKey), (created.Settings.Kind, created.Protocol, created.CredentialType));
    }

    // A Vertex AI connection names a project and a location, chooses one of its two protocols and accepts only a service account key with an
    // RSA private key.
    [Fact]
    public async Task Vertex_connections_name_a_project_and_location_and_take_a_service_account_key()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        using var rsa = RSA.Create(2048);
        var key = new AiGoogleServiceAccountKeyCredentialInput
        {
            ClientEmail = "corfedo@my-project.iam.gserviceaccount.com", PrivateKeyId = "0123abcd", PrivateKey = rsa.ExportPkcs8PrivateKeyPem()
        };
        var settings = new VertexConnectionSettings { ProjectId = "my-project", Location = "us-central1" };
        foreach (var invalid in new[] { settings with { ProjectId = "1project" }, settings with { ProjectId = "proj" }, settings with { ProjectId = "my-project-" },
                     settings with { Location = "US-CENTRAL1" }, settings with { Location = "us-central1-aiplatform.googleapis.com" } })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(invalid.Validate).Code);
        using var small = RSA.Create(1024);
        foreach (var invalid in new[] { key with { ClientEmail = "corfedo" }, key with { PrivateKeyId = "key id" },
                     key with { PrivateKey = rsa.ExportSubjectPublicKeyInfoPem() }, key with { PrivateKey = small.ExportPkcs8PrivateKeyPem() }, key with { PrivateKey = "key" } })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(invalid.Validate).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new CreateAiProviderRequest
            { Name = "Vertex", Settings = settings, Credential = key }, fixture.Authority))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new CreateAiProviderRequest
            { Name = "Vertex", Settings = settings, Protocol = AiProviderProtocol.Gemini, Credential = new AiApiKeyCredentialInput { Key = "vertex-key" } },
            fixture.Authority))).Code);

        var created = (await Invoke(host, new CreateAiProviderRequest { Name = "Vertex", Settings = settings, Protocol = AiProviderProtocol.AnthropicMessages,
            Credential = key }, fixture.Authority)).Provider;
        Assert.Equal((settings, AiProviderProtocol.AnthropicMessages, AiProviderCredentialType.GoogleServiceAccountKey),
            ((VertexConnectionSettings)created.Settings, created.Protocol, created.CredentialType));
        await using var db = fixture.TenantDb();
        Assert.Equal("ai.provider.google-service-account-key", (await db.SecretEnvelopes.SingleAsync(Ct)).Purpose);
    }

    // Under the default strict egress a compatible endpoint is HTTPS by host name; the insecure mode of a local stack allows HTTP and literals.
    [Fact]
    public async Task Base_urls_follow_the_deployment_egress_mode()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var strict = await StartAsync(fixture);
        foreach (var url in new[] { "http://llm.example.com/v1", "https://10.0.0.5/v1", "https://[fd00::5]/v1" })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(strict, new CreateAiProviderRequest
                { Name = "Gateway", Settings = new OpenAiCompatibleConnectionSettings { BaseUrl = url },
                    Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority))).Code);
        var created = (await Invoke(strict, new CreateAiProviderRequest
            { Name = "Gateway", Settings = new OpenAiCompatibleConnectionSettings { BaseUrl = "https://llm.example.com/v1" },
                Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority)).Provider;
        var change = new ChangeAiProviderRequest
        {
            ProviderConnectionId = created.ProviderConnectionId, Name = created.Name, Settings = new OpenAiCompatibleConnectionSettings { BaseUrl = "http://127.0.0.1:8400/v1" },
                Credential = new AiApiKeyCredentialInput { Key = "sk" }, Enabled = true,
            ExpectedRevision = created.Revision
        };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(strict, change, fixture.Authority))).Code);
        using var insecure = await StartAsync(fixture, new() { Mode = ProviderEgressMode.Insecure });
        Assert.Equal(change.Settings, (await Invoke(insecure, change, fixture.Authority)).Provider.Settings);
    }

    // An unfinished run with a cost cap keeps its model's price until it finishes, although no profile has a cost cap.
    [Fact]
    public async Task Prices_an_unfinished_run_depends_on_cannot_be_removed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        using var host = await StartAsync(fixture);
        await Invoke(host, new StartAgentRunRequest
        {
            ClientMessageId = Guid.NewGuid(), Text = "Where is the index built?", ProfileId = seeded.Profile, Limits = new() { CostCap = 2m }
        }, fixture.Authority);
        long revision;
        await using (var db = fixture.TenantDb()) revision = (await db.AiProviderConnections.SingleAsync(Ct)).Revision;
        var clear = new SetAiProviderPricesRequest { ProviderConnectionId = seeded.Connection, Prices = [], ExpectedRevision = revision };
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, clear, fixture.Authority))).Code);
        await using (var db = fixture.TenantDb())
            await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, Corfedo.Data.Entities.Ai.AgentRunOutcome.Completed)
                .SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
        Assert.Empty((await Invoke(host, clear, fixture.Authority)).Provider.Prices);
    }

    private static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, Corfedo.Contracts.Execution.InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, ProviderEgress? egress = null)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.GatewayAndAiApi,
            configuration: egress is null ? null : ProfileHost.Values(egress));
        await host.StartAsync(Ct);
        return host;
    }
}
