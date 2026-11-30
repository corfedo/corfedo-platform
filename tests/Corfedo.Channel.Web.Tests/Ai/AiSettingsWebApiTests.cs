using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace Corfedo.Channel.Web.Tests.Ai;

[Trait("Category", "Integration")]
// Each test takes a workspace of its own on hosts the class shares.
public sealed class AiSettingsWebApiTests(AiWebHosts hosts) : IClassFixture<AiWebHosts>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // An administrator re-keys and prices a provider, then publishes, makes default and deletes a profile on it and deletes the provider;
    // stale revisions conflict.
    [Fact]
    public async Task An_administrator_manages_providers_and_profiles()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;
        var provider = await ReadAsync(await f.Post("/web-api/ai/providers", new { name = "Mock", kind = "Anthropic", credential = new { apiKey = new { key = "sk-mock-key" } } }, csrf));
        var providerPath = $"/web-api/ai/providers/{provider.GetProperty("providerConnectionId").GetGuid()}";

        var changed = await ReadAsync(await f.Post(providerPath, new
        {
            name = "Mock 2", credential = new { apiKey = new { key = "sk-new-key" } }, enabled = true, expectedRevision = provider.GetProperty("revision").GetString()
        }, csrf));
        Assert.Equal(("Mock 2", "2"), (changed.GetProperty("name").GetString(), changed.GetProperty("revision").GetString()));
        using (var stale = await f.Post(providerPath, new { name = "Mock 3", enabled = true, expectedRevision = "1" }, csrf))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var priced = await ReadAsync(await f.Post($"{providerPath}/prices", new
        {
            prices = new[] { new { model = "claude-haiku-5-5", tiers = new[] { new { fromInputTokens = 0, inputPerMillion = 1m, outputPerMillion = 5m } } } },
            expectedRevision = "2"
        }, csrf));
        var tier = priced.GetProperty("prices")[0].GetProperty("tiers")[0];
        Assert.Equal((1m, 5m), (tier.GetProperty("inputPerMillion").GetDecimal(), tier.GetProperty("outputPerMillion").GetDecimal()));
        var limited = await ReadAsync(await f.Post($"{providerPath}/limits", new
        {
            limits = new[] { new { model = "claude-haiku-5-5", contextWindow = 1_000_000, maximumOutputTokens = 128_000, structuredOutput = true } },
            expectedRevision = "3"
        }, csrf));
        var limits = limited.GetProperty("limits")[0];
        Assert.Equal(("4", 1_000_000, 128_000, true), (limited.GetProperty("revision").GetString(), limits.GetProperty("contextWindow").GetInt32(),
            limits.GetProperty("maximumOutputTokens").GetInt32(), limits.GetProperty("structuredOutput").GetBoolean()));
        using (var listed = await f.Get("/web-api/ai/providers"))
            Assert.DoesNotContain("sk-", await listed.Content.ReadAsStringAsync(Ct));

        var settings = new
        {
            description = "Answers questions.", providerConnectionId = provider.GetProperty("providerConnectionId").GetGuid(), model = "claude-haiku-5-5",
            tools = new[] { "search_code" }, outputTokensPerCall = 2048
        };
        var profile = await ReadAsync(await f.Post("/web-api/ai/profiles", new { name = "Helper", settings }, csrf));
        Assert.Equal((2048, 40), (profile.GetProperty("settings").GetProperty("outputTokensPerCall").GetInt32(),
            profile.GetProperty("settings").GetProperty("modelCallBudget").GetInt32()));
        var profilePath = $"/web-api/ai/profiles/{profile.GetProperty("profileId").GetGuid()}";
        var published = await ReadAsync(await f.Post(profilePath, new
        {
            name = "Helper", settings = settings with { description = "Answers code questions." }, availability = "AllMembers",
            expectedRevision = profile.GetProperty("revision").GetString()
        }, csrf));
        Assert.Equal((2, "Answers code questions."), (published.GetProperty("version").GetInt32(), published.GetProperty("settings").GetProperty("description").GetString()));
        var managed = (await ReadAsync(await f.Get("/web-api/ai/profiles/managed"))).GetProperty("profiles").EnumerateArray()
            .Single(x => x.GetProperty("profileId").GetGuid() == profile.GetProperty("profileId").GetGuid());
        Assert.Equal(("AllMembers", 2), (managed.GetProperty("availability").GetString(), managed.GetProperty("version").GetInt32()));

        var profiles = await ReadAsync(await f.Get("/web-api/ai/profiles/managed"));
        using (var made = await f.Post("/web-api/ai/profiles/default", new { profileId = profile.GetProperty("profileId").GetGuid(),
                   expectedRevision = profiles.GetProperty("settingsRevision").GetString() }, csrf))
            Assert.Equal(HttpStatusCode.NoContent, made.StatusCode);
        Assert.True((await ReadAsync(await f.Get("/web-api/ai/profiles"))).GetProperty("profiles").EnumerateArray()
            .Single(x => x.GetProperty("profileId").GetGuid() == profile.GetProperty("profileId").GetGuid()).GetProperty("isDefault").GetBoolean());

        using (var noGroups = await f.Post(profilePath, new { name = "Helper", settings, availability = "Groups", groupIds = Array.Empty<Guid>(),
                   expectedRevision = published.GetProperty("revision").GetString() }, csrf))
            Assert.Equal(HttpStatusCode.BadRequest, noGroups.StatusCode);
        using (var deleted = await f.Post($"{profilePath}/delete", new { expectedRevision = published.GetProperty("revision").GetString() }, csrf))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.DoesNotContain((await ReadAsync(await f.Get("/web-api/ai/profiles"))).GetProperty("profiles").EnumerateArray(),
            x => x.GetProperty("profileId").GetGuid() == profile.GetProperty("profileId").GetGuid());
        using (var deleted = await f.Post($"{providerPath}/delete", new { expectedRevision = limited.GetProperty("revision").GetString() }, csrf))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.DoesNotContain((await ReadAsync(await f.Get("/web-api/ai/providers"))).GetProperty("providers").EnumerateArray(),
            x => x.GetProperty("name").GetString() == "Mock 2");
    }

    // An Amazon Bedrock provider takes its Region, its protocol and an access key; the view shows the Region and credential type, never the
    // secret, and a request mixing another service's settings or two credentials is rejected.
    [Fact]
    public async Task An_administrator_adds_a_Bedrock_provider_with_an_access_key()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;
        var accessKey = new { accessKeyId = "AKIAIOSFODNN7EXAMPLE", secretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY" };
        using (var mixed = await f.Post("/web-api/ai/providers", new { name = "Bedrock", kind = "Bedrock", protocol = "AnthropicMessages",
                   settings = new { bedrock = new { region = "us-east-1" }, openAiCompatible = new { baseUrl = "https://llm.example.com/v1" } },
                   credential = new { awsAccessKey = accessKey } }, csrf))
            Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        using (var twoCredentials = await f.Post("/web-api/ai/providers", new { name = "Bedrock", kind = "Bedrock", protocol = "AnthropicMessages",
                   settings = new { bedrock = new { region = "us-east-1" } }, credential = new { awsAccessKey = accessKey, apiKey = new { key = "k" } } }, csrf))
            Assert.Equal(HttpStatusCode.BadRequest, twoCredentials.StatusCode);

        var created = await ReadAsync(await f.Post("/web-api/ai/providers", new { name = "Bedrock", kind = "Bedrock", protocol = "AnthropicMessages",
            settings = new { bedrock = new { region = "us-east-1" } }, credential = new { awsAccessKey = accessKey } }, csrf));
        Assert.Equal(("Bedrock", "AnthropicMessages", "AwsAccessKey", "us-east-1"), (created.GetProperty("kind").GetString(),
            created.GetProperty("protocol").GetString(), created.GetProperty("credentialType").GetString(),
            created.GetProperty("settings").GetProperty("bedrock").GetProperty("region").GetString()));
        using var listed = await f.Get("/web-api/ai/providers");
        Assert.DoesNotContain("EXAMPLEKEY", await listed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    // A Microsoft Foundry provider takes its resource, its protocol and a service principal; the view shows the resource and credential type,
    // never the client secret.
    [Fact]
    public async Task An_administrator_adds_a_Foundry_provider_with_a_service_principal()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;
        var principal = new { tenantId = "11111111-2222-3333-4444-555555555555", clientId = "66666666-7777-8888-9999-000000000000", clientSecret = "client~SECRETVALUE" };
        using (var missing = await f.Post("/web-api/ai/providers", new { name = "Foundry", kind = "Foundry", protocol = "OpenAiResponses",
                   credential = new { azureServicePrincipal = principal } }, csrf))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var created = await ReadAsync(await f.Post("/web-api/ai/providers", new { name = "Foundry", kind = "Foundry", protocol = "OpenAiResponses",
            settings = new { foundry = new { resource = "contoso-ai" } }, credential = new { azureServicePrincipal = principal } }, csrf));
        Assert.Equal(("Foundry", "OpenAiResponses", "AzureServicePrincipal", "contoso-ai"), (created.GetProperty("kind").GetString(),
            created.GetProperty("protocol").GetString(), created.GetProperty("credentialType").GetString(),
            created.GetProperty("settings").GetProperty("foundry").GetProperty("resource").GetString()));
        using var listed = await f.Get("/web-api/ai/providers");
        Assert.DoesNotContain("SECRETVALUE", await listed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    // A Gemini API provider takes no settings and implies its protocol.
    [Fact]
    public async Task An_administrator_adds_a_Gemini_provider()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;
        var created = await ReadAsync(await f.Post("/web-api/ai/providers", new { name = "Gemini", kind = "Gemini", credential = new { apiKey = new { key = "gemini-key" } } }, csrf));
        Assert.Equal(("Gemini", "Gemini", "ApiKey"), (created.GetProperty("kind").GetString(), created.GetProperty("protocol").GetString(),
            created.GetProperty("credentialType").GetString()));
    }

    // A Google Vertex AI provider takes its project, location and protocol and a service account key; the view shows the settings and
    // credential type, never the private key. Two credential objects are refused.
    [Fact]
    public async Task An_administrator_adds_a_Vertex_provider_with_a_service_account_key()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var key = new { clientEmail = "corfedo@my-project.iam.gserviceaccount.com", privateKeyId = "0123abcd", privateKey = pem };
        var settings = new { vertex = new { projectId = "my-project", location = "global" } };
        using (var both = await f.Post("/web-api/ai/providers", new { name = "Vertex", kind = "Vertex", protocol = "Gemini", settings,
                   credential = new { apiKey = new { key = "vertex-key" }, googleServiceAccountKey = key } }, csrf))
            Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);

        var created = await ReadAsync(await f.Post("/web-api/ai/providers", new { name = "Vertex", kind = "Vertex", protocol = "Gemini", settings,
            credential = new { googleServiceAccountKey = key } }, csrf));
        var vertex = created.GetProperty("settings").GetProperty("vertex");
        Assert.Equal(("Vertex", "Gemini", "GoogleServiceAccountKey", "my-project", "global"), (created.GetProperty("kind").GetString(),
            created.GetProperty("protocol").GetString(), created.GetProperty("credentialType").GetString(), vertex.GetProperty("projectId").GetString(),
            vertex.GetProperty("location").GetString()));
        using var listed = await f.Get("/web-api/ai/providers");
        Assert.DoesNotContain(pem.Split('\n')[1], await listed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    // Limits start at the defaults (revision 0); setting them returns the new revision with the tenant's spend, and overrides are listed.
    [Fact]
    public async Task An_administrator_sets_spending_limits_and_overrides()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;
        var initial = await ReadAsync(await f.Get("/web-api/ai/limits"));
        Assert.Equal(("0", 0m), (initial.GetProperty("revision").GetString(), initial.GetProperty("tenantSpend").GetDecimal()));

        // The seeded profile's model has no price, and limits need a price for every selected model.
        using (var unpriced = await f.Post("/web-api/ai/limits", new { tenantMonthlyLimit = 100m, expectedRevision = "0" }, csrf))
            Assert.Equal(HttpStatusCode.Conflict, unpriced.StatusCode);
        var provider = (await ReadAsync(await f.Get("/web-api/ai/providers"))).GetProperty("providers")[0];
        await ReadAsync(await f.Post($"/web-api/ai/providers/{provider.GetProperty("providerConnectionId").GetGuid()}/prices", new
        {
            prices = new[] { new { model = "claude-haiku-5-5", tiers = new[] { new { fromInputTokens = 0, inputPerMillion = 1m, outputPerMillion = 5m } } } },
            expectedRevision = provider.GetProperty("revision").GetString()
        }, csrf));
        var set = await ReadAsync(await f.Post("/web-api/ai/limits", new { tenantMonthlyLimit = 100m, actorMonthlyLimit = 10m, expectedRevision = "0" }, csrf));
        Assert.Equal(("1", 100m, 10m), (set.GetProperty("revision").GetString(), set.GetProperty("tenantMonthlyLimit").GetDecimal(),
            set.GetProperty("actorMonthlyLimit").GetDecimal()));

        var actor = (await f.SessionAsync()).ActorId;
        var limited = await ReadAsync(await f.Post($"/web-api/ai/limits/overrides/{actor}", new { monthlyLimit = 25m }, csrf));
        Assert.Equal(25m, limited.GetProperty("monthlyLimit").GetDecimal());
        var overrides = (await ReadAsync(await f.Get("/web-api/ai/limits/overrides"))).GetProperty("overrides").EnumerateArray().ToArray();
        Assert.Equal((actor, 25m), (overrides.Single().GetProperty("actorId").GetGuid(), overrides.Single().GetProperty("monthlyLimit").GetDecimal()));
        await ReadAsync(await f.Post($"/web-api/ai/limits/overrides/{actor}", new { monthlyLimit = (decimal?)null }, csrf));
        Assert.Empty((await ReadAsync(await f.Get("/web-api/ai/limits/overrides"))).GetProperty("overrides").EnumerateArray());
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
