using Corfedo.Contracts.Execution;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Corfedo.Channel.Api.Composition;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Troupe.AspNetCore;
using Corfedo.Troupe.Testing;

namespace Corfedo.Channel.Api.Tests.Contracts;

[Trait("Category", "Integration")]
public sealed class ApiContractTests
{
    [Fact]
    public async Task In_process_description_uses_served_catalogue_security_and_strict_wire_metadata()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [], EnvironmentName = Environments.Production,
            ApplicationName = typeof(Corfedo.Host.Commands.OAuthAdministrationCommand).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        // The description describe-api writes: the public API channel with its document, composed with routing alone.
        builder.ComposeForTest<PlatformComposition>(root => root.Requires<Routing>().Requires<PublicApiDescription>());
        await using var app = builder.Build();
        app.UseComposition();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var description = await app.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("api-v1")
            .GetOpenApiDocumentAsync(cancellationToken: TestContext.Current.CancellationToken);
        using var serialized = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        description.SerializeAsV31(new OpenApiJsonWriter(serialized));
        await app.StopAsync(TestContext.Current.CancellationToken);
        var text = serialized.ToString();
        using var document = JsonDocument.Parse(text);
        var paths = document.RootElement.GetProperty("paths");
        Assert.DoesNotContain(typeof(Corfedo.Contracts.Identity.GetPersonalApiKeyPolicyRequest), Corfedo.Generated.Operations.Create().Operations.Where(x => x.Exposure.Contains(Corfedo.Contracts.Execution.PlatformRole.Api)).Select(x => x.Request));
        foreach (var operation in new[] { typeof(Corfedo.Contracts.Identity.GetApiKeyPolicyRequest), typeof(Corfedo.Contracts.Identity.SetTenantApiKeyPolicyRequest), typeof(Corfedo.Contracts.Identity.SetMemberApiKeyPolicyRequest), typeof(Corfedo.Contracts.Identity.CreatePersonalApiKeyRequest), typeof(Corfedo.Contracts.Identity.CreateServiceAccountApiKeyRequest), typeof(Corfedo.Contracts.Identity.ReplaceApiKeyPublicKeysRequest), typeof(Corfedo.Contracts.Identity.ListApiKeyRepositoryChoicesRequest), typeof(Corfedo.Contracts.Identity.CheckApiKeyRepositoriesRequest), typeof(Corfedo.Contracts.Identity.ListServiceAccountsRequest), typeof(Corfedo.Contracts.Identity.CreateServiceAccountRequest), typeof(Corfedo.Contracts.Identity.ChangeServiceAccountRequest) })
            Assert.DoesNotContain(operation, Corfedo.Generated.Operations.Create().Operations.Where(x => x.Exposure.Contains(Corfedo.Contracts.Execution.PlatformRole.Api)).Select(x => x.Request));
        Assert.DoesNotContain(paths.EnumerateObject(), x => x.Name.Contains("api-keys", StringComparison.Ordinal));
        var expected = new Dictionary<string, string>
        {
            ["/api/v1/connection"] = "getConnection", ["/api/v1/repositories"] = "listRepositories",
            ["/api/v1/scope/lookup"] = "lookupScope", ["/api/v1/search"] = "searchCode", ["/api/v1/code/file"] = "readFile",
            ["/api/v1/code/tree"] = "listTree", ["/api/v1/code/symbols"] = "listFileSymbols", ["/api/v1/code/chunks"] = "readChunks",
            ["/api/v1/symbols/lookup"] = "lookupSymbols", ["/api/v1/completions"] = "completeCode"
        };
        var ai = new Dictionary<string, (string Method, string OperationId)>
        {
            ["/api/v1/ai/messages"] = ("post", "sendAiMessage"), ["/api/v1/ai/conversations/{conversationId}/tool-results"] = ("post", "submitAiToolResults"),
            ["/api/v1/ai/runs/{runId}/events"] = ("get", "streamAiRunEvents"), ["/api/v1/ai/runs/{runId}"] = ("get", "getAiRun"),
            ["/api/v1/ai/runs/{runId}/cancel"] = ("post", "cancelAiRun"), ["/api/v1/ai/profiles"] = ("get", "listAiProfiles"),
            ["/api/v1/ai/conversations"] = ("get", "listAiConversations"), ["/api/v1/ai/conversations/{conversationId}"] = ("get", "getAiConversation")
        };
        const string Dependencies = "corfedo:repositories:dependencies:read", Security = "corfedo:repositories:security:read";
        var reads = new Dictionary<string, (string Method, string OperationId, string Scope, bool Text)>
        {
            ["/api/v1/dependencies"] = ("post", "listDependencies", Dependencies, true), ["/api/v1/packages/complete"] = ("post", "completePackages", Dependencies, true),
            ["/api/v1/packages/usage"] = ("post", "getPackageUsage", Dependencies, false),
            ["/api/v1/packages/uses"] = ("post", "listPackageUses", Dependencies, true),
            ["/api/v1/security/findings"] = ("post", "listSecurityFindings", Security, true), ["/api/v1/security/finding"] = ("post", "getSecurityFinding", Security, true),
            ["/api/v1/security/package-findings"] = ("post", "listPackageFindings", Security, false),
            ["/api/v1/security/advisories"] = ("post", "listAdvisories", Security, true),
            ["/api/v1/security/advisories/{advisoryId}"] = ("get", "getAdvisory", Security, true)
        };
        // Dependency and security reads require their own scope; reads with a tool form also answer text/plain.
        foreach (var (path, (method, operationId, scope, plain)) in reads)
        {
            var operation = paths.GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.Equal([scope], operation.GetProperty("security")[0].GetProperty("corfedoOAuth").EnumerateArray().Select(x => x.GetString()).ToArray());
            Assert.Equal(method == "post", operation.TryGetProperty("requestBody", out _));
            var content = operation.GetProperty("responses").GetProperty("200").GetProperty("content");
            Assert.Equal(plain ? ["application/json", "text/plain"] : new[] { "application/json" }, content.EnumerateObject().Select(x => x.Name).Order().ToArray());
            Assert.Equal("#/components/schemas/ApiFailure", operation.GetProperty("responses").GetProperty("403").GetProperty("content").GetProperty("application/json")
                .GetProperty("schema").GetProperty("$ref").GetString());
        }
        // Saved contexts: reads need the read scope; writes need the personal or the workspace write scope, each with code read.
        var contexts = new (string Path, string Method, string OperationId, string Scope)[]
        {
            ("/api/v1/contexts", "get", "listContexts", "corfedo:tenant:contexts:read"), ("/api/v1/contexts", "post", "createContext", "corfedo:tenant:contexts:write"),
            ("/api/v1/contexts/{contextId}", "get", "getContext", "corfedo:tenant:contexts:read"),
            ("/api/v1/contexts/{contextId}", "patch", "changeContext", "corfedo:tenant:contexts:write"),
            ("/api/v1/contexts/{contextId}", "delete", "deleteContext", "corfedo:tenant:contexts:write")
        };
        Assert.Equal(expected.Count + ai.Count + reads.Count + contexts.Select(x => x.Path).Distinct().Count(), paths.EnumerateObject().Count());
        foreach (var (path, method, operationId, scope) in contexts)
        {
            var operation = paths.GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            var alternatives = operation.GetProperty("security").EnumerateArray()
                .Select(x => x.GetProperty("corfedoOAuth").EnumerateArray().Select(y => y.GetString()!).ToArray()).ToArray();
            Assert.Equal(scope.EndsWith(":read", StringComparison.Ordinal) ? [[scope, "corfedo:repositories:code:read"]]
                : new[] { new[] { scope, "corfedo:repositories:code:read" }, ["corfedo:tenant:workspace-contexts:write", "corfedo:repositories:code:read"] }, alternatives);
        }
        Assert.Equal("revision", Assert.Single(paths.GetProperty("/api/v1/contexts/{contextId}").GetProperty("delete").GetProperty("parameters").EnumerateArray(),
            x => x.GetProperty("in").GetString() == "query").GetProperty("name").GetString());
        Assert.Equal("deleteAiConversation", paths.GetProperty("/api/v1/ai/conversations/{conversationId}").GetProperty("delete").GetProperty("operationId").GetString());
        foreach (var (path, (method, operationId)) in ai)
        {
            var operation = paths.GetProperty(path).GetProperty(method);
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.Equal(operationId == "sendAiMessage" ? ["corfedo:ai:invoke", "corfedo:repositories:code:read"] : new[] { "corfedo:ai:invoke" },
                operation.GetProperty("security")[0].GetProperty("corfedoOAuth").EnumerateArray().Select(x => x.GetString()).ToArray());
            var content = operation.GetProperty("responses").GetProperty("200").GetProperty("content");
            if (operationId is "sendAiMessage" or "submitAiToolResults")
                Assert.Equal("#/components/schemas/AiRunResult", content.GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());
            if (operationId is "sendAiMessage" or "submitAiToolResults" or "streamAiRunEvents")
                Assert.Equal("#/components/schemas/AiRunEvent", content.GetProperty("text/event-stream").GetProperty("x-corfedo-events").GetProperty("$ref").GetString());
        }
        foreach (var (path, operationId) in expected)
        {
            var operation = paths.GetProperty(path).GetProperty(operationId is "getConnection" or "listRepositories" ? "get" : "post");
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            var scopes = operation.GetProperty("security")[0].GetProperty("corfedoOAuth").EnumerateArray().Select(x => x.GetString()).ToArray();
            Assert.Equal(operationId == "getConnection" ? [] : new[] { "corfedo:repositories:code:read" }, scopes);
            Assert.Equal(1, operation.GetProperty("security").GetArrayLength());
            if (operationId is not "getConnection" and not "listRepositories")
            {
                var body = operation.GetProperty("requestBody");
                Assert.True(body.GetProperty("required").GetBoolean());
                Assert.Equal("application/json", Assert.Single(body.GetProperty("content").EnumerateObject()).Name);
            }
            var responses = operation.GetProperty("responses");
            foreach (var status in new[] { "400", "401", "403", "404", "409", "410", "413", "415", "429", "500", "503", "504" })
                Assert.Equal("#/components/schemas/ApiFailure", responses.GetProperty(status).GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());
            Assert.True(responses.GetProperty("401").GetProperty("headers").TryGetProperty("WWW-Authenticate", out _));
            Assert.True(responses.GetProperty("503").GetProperty("headers").TryGetProperty("Retry-After", out _));
            Assert.True(responses.GetProperty("200").GetProperty("headers").TryGetProperty("X-Correlation-ID", out _));
        }
        var components = document.RootElement.GetProperty("components");
        var flows = components.GetProperty("securitySchemes").GetProperty("corfedoOAuth").GetProperty("flows");
        foreach (var flow in new[] { "authorizationCode", "clientCredentials" })
            Assert.Equal(["corfedo:repositories:code:read", "corfedo:repositories:dependencies:read", "corfedo:repositories:security:read", "corfedo:ai:invoke",
                "corfedo:tenant:contexts:read", "corfedo:tenant:contexts:write", "corfedo:tenant:workspace-contexts:write"],
                flows.GetProperty(flow).GetProperty("scopes").EnumerateObject().Select(x => x.Name).ToArray());
        var schemas = components.GetProperty("schemas");
        var options = schemas.GetProperty("CodeSearchOptions").GetProperty("properties");
        Assert.Equal(new[] { "null", "integer" }, options.GetProperty("pageSize").GetProperty("type").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("^(0|[1-9][0-9]*)$", schemas.GetProperty("CodeSearchExecution").GetProperty("properties").GetProperty("workUnits").GetProperty("pattern").GetString());
        Assert.False(schemas.GetProperty("ScopeExclusion").GetProperty("properties").GetProperty("value").TryGetProperty("pattern", out _));
        Assert.False(schemas.GetProperty("SearchCode").GetProperty("additionalProperties").GetBoolean());
        // A search page is the page of results with its coverage and continuation; it has no route, count or facets.
        var page = schemas.GetProperty("CodeSearchPage").GetProperty("properties");
        foreach (var removed in new[] { "route", "routeCause", "count", "facets" }) Assert.False(page.TryGetProperty(removed, out _), removed);
        AssertReferences(document.RootElement, schemas);
        // The run event union: a oneOf whose members fix their type, which is the SSE event name.
        var events = schemas.GetProperty("AiRunEvent");
        Assert.Equal("type", events.GetProperty("discriminator").GetProperty("propertyName").GetString());
        foreach (var member in events.GetProperty("discriminator").GetProperty("mapping").EnumerateObject())
        {
            var schema = schemas.GetProperty(member.Value.GetString()!["#/components/schemas/".Length..]);
            Assert.Equal(member.Name, schema.GetProperty("properties").GetProperty("type").GetProperty("const").GetString());
            Assert.Contains("type", schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        }
        Assert.Equal(events.GetProperty("discriminator").GetProperty("mapping").EnumerateObject().Count(), events.GetProperty("oneOf").GetArrayLength());
        // Requests and results address code by repository, path and revision; no internal build identity is public. AI schemas name run
        // snapshots and message ordinals, which are run and conversation state.
        var search = schemas.EnumerateObject().Where(schema => !schema.Name.StartsWith("Ai", StringComparison.Ordinal)).ToArray();
        var names = search.Select(schema => schema.Name).Concat(search.SelectMany(schema => PropertyNames(schema.Value))).ToArray();
        foreach (var internalName in new[] { "build", "attempt", "partition", "ordinal", "snapshot", "pin" })
            Assert.DoesNotContain(names, name => name.Contains(internalName, StringComparison.OrdinalIgnoreCase));
        foreach (var hidden in new[] { "InvocationAuthority", "ClientCredentialAuthority", "TokenId", "AuthorizationId", "UpstreamAuthentication", "artifactsExamined", "retainedResults", "history" })
            Assert.DoesNotContain(hidden, text, StringComparison.Ordinal);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Corfedo.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var committed = await File.ReadAllTextAsync(Path.Combine(directory!.FullName, "openapi", "api-v1.json"), TestContext.Current.CancellationToken);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(committed), JsonNode.Parse(text)), "Regenerate the checked-in description from real endpoint metadata.");
    }
    private static IEnumerable<string> PropertyNames(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(member =>
            member.Name == "properties" && member.Value.ValueKind == JsonValueKind.Object
                ? member.Value.EnumerateObject().Select(property => property.Name).Concat(PropertyNames(member.Value))
                : PropertyNames(member.Value)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(PropertyNames),
        _ => []
    };

    private static void AssertReferences(JsonElement value, JsonElement schemas)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } reference
                    && reference.StartsWith("#/components/schemas/", StringComparison.Ordinal))
                    Assert.True(schemas.TryGetProperty(reference["#/components/schemas/".Length..], out _), reference);
                AssertReferences(property.Value, schemas);
            }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) AssertReferences(item, schemas);
    }

}
