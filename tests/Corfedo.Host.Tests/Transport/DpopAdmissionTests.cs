using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Host.Tests.Transport;

[Trait("Category", "Integration")]
public sealed class DpopAdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly Uri ApiEndpoint = new(OAuthWorld.ApiUri, "api/v1/connection");

    private static HttpRequestMessage Request(string token, string? proof, string scheme = "DPoP", string path = "/api/v1/connection")
    {
        // The MCP server admits its POST endpoint only; other methods answer 405 before admission.
        var request = new HttpRequestMessage(path == "/mcp" ? HttpMethod.Post : HttpMethod.Get, path);
        request.Headers.Authorization = new(scheme, token);
        if (proof is not null) request.Headers.Add("DPoP", proof);
        return request;
    }

    private static async Task RejectedAsync(HttpClient client, HttpRequestMessage request, string error)
    {
        using (request)
        using (var response = await client.SendAsync(request, Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal($"DPoP algs=\"ES256\", error=\"{error}\"", response.Headers.WwwAuthenticate.ToString());
        }
    }

    [Fact]
    public async Task Api_key_binding_fields_host_origin_and_replay_are_enforced_across_processes()
    {
        await using var deployment = await DpopDeployment.StartAsync();
        using var signing = new ApiKeySigningKey();
        using var proof = new DpopKey();
        using var other = new DpopKey();
        var key = await ApiKeyWorld.CreateAsync(deployment.World, "Resource admission", deployment.World.Identity.Tenant, signing);
        var issued = await OAuthClient.AssertionAsync(deployment.Issuer, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof);
        Assert.True(issued.Succeeded, issued.Error);
        var token = issued.AccessToken!;
        await RejectedAsync(deployment.Api, Request(token, proof.Proof("GET", ApiEndpoint, token), "Bearer"), "invalid_token");
        await RejectedAsync(deployment.Api, Request(token, null), "invalid_dpop_proof");
        foreach (var invalid in new[]
        {
            proof.Proof("GET", ApiEndpoint, "another-token"), proof.Proof("POST", ApiEndpoint, token),
            proof.Proof("GET", new Uri(OAuthWorld.ApiUri, "api/v1/repositories"), token),
            other.Proof("GET", ApiEndpoint, token), "not-a-proof"
        }) await RejectedAsync(deployment.Api, Request(token, invalid), "invalid_dpop_proof");
        var duplicate = Request(token, proof.Proof("GET", ApiEndpoint, token));
        duplicate.Headers.Add("DPoP", proof.Proof("GET", ApiEndpoint, token));
        await RejectedAsync(deployment.Api, duplicate, "invalid_dpop_proof");

        // A proof for another workspace's host fails at this host; an unknown host never reaches admission.
        await RejectedAsync(deployment.Api, Request(token, proof.Proof("GET", new Uri(OAuthWorld.OtherIssuerUri, "api/v1/connection"), token)), "invalid_dpop_proof");
        using (var hostile = Request(token, proof.Proof("GET", new Uri("https://attacker.test/api/v1/connection"), token)))
        {
            hostile.Headers.Host = "attacker.test";
            using var response = await deployment.Api.SendAsync(hostile, Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        var valid = proof.Proof("GET", ApiEndpoint, token);
        using (var request = Request(token, valid))
        {
            using var response = await deployment.Api.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            Assert.Equal(key.ClientConnectionId.ToString(), body.RootElement.GetProperty("clientConnectionId").GetString());
            Assert.Equal("apiKey", body.RootElement.GetProperty("kind").GetString());
            Assert.Equal("serviceAccount", body.RootElement.GetProperty("actorKind").GetString());
            Assert.Equal("Resource admission", body.RootElement.GetProperty("label").GetString());
            Assert.True(body.RootElement.GetProperty("dpopBound").GetBoolean());
        }
        await RejectedAsync(deployment.Api, Request(token, valid), "invalid_dpop_proof");
        using (var query = Request(token, proof.Proof("GET", new Uri(OAuthWorld.ApiUri, "api/v1/repositories"), token), path: "/api/v1/repositories?limit=1"))
        {
            using var response = await deployment.Api.SendAsync(query, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var source = new JsonWebToken(token);
        var unbound = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = OAuthWorld.IssuerUri.AbsoluteUri, Audience = OAuthWorld.ApiUri.AbsoluteUri, TokenType = "at+jwt",
            IssuedAt = DateTime.UtcNow, Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = source.Claims.Where(x => x.Type is not ("iss" or "aud" or "iat" or "exp" or "nbf" or "cnf"))
                .GroupBy(x => x.Type).ToDictionary(x => x.Key, x => (object)(x.Count() == 1 ? x.First().Value : x.Select(c => c.Value).ToArray())),
            SigningCredentials = new(deployment.World.SigningKey, SecurityAlgorithms.RsaSha256)
        });
        await RejectedAsync(deployment.Api, Request(unbound, null, "Bearer"), "invalid_token");
        using var usable = await deployment.Api.SendAsync(Request(token, proof.Proof("GET", ApiEndpoint, token)), Ct);
        Assert.Equal(HttpStatusCode.OK, usable.StatusCode);
    }

    [Fact]
    public async Task Bound_interactive_tokens_work_on_api_and_mcp_and_never_as_bearer()
    {
        await using var deployment = await DpopDeployment.StartAsync();
        using var proof = new DpopKey();
        var api = await deployment.InteractiveTokenAsync("cli-api", OAuthWorld.ApiUri, proof);
        using (var response = await deployment.Api.SendAsync(Request(api, proof.Proof("GET", ApiEndpoint, api)), Ct))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await RejectedAsync(deployment.Api, Request(api, null, "Bearer"), "invalid_token");
        var mcp = await deployment.InteractiveTokenAsync("cli-mcp", OAuthWorld.McpUri, proof);
        await RejectedAsync(deployment.Mcp, Request(mcp, null, "Bearer", "/mcp"), "invalid_token");
        await RejectedAsync(deployment.Mcp, Request(mcp, null, path: "/mcp"), "invalid_dpop_proof");
        using var initialize = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new
            { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "dpop-test", version = "1" } } })
        };
        initialize.Headers.Authorization = new("DPoP", mcp);
        initialize.Headers.Add("DPoP", proof.Proof("POST", OAuthWorld.McpUri, mcp));
        initialize.Headers.Add("Accept", "application/json, text/event-stream");
        using var accepted = await deployment.Mcp.SendAsync(initialize, Ct);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var bearer = await deployment.InteractiveTokenAsync("third-party", OAuthWorld.ApiUri, null);
        using var unbound = await deployment.Api.SendAsync(Request(bearer, null, "Bearer"), Ct);
        Assert.Equal(HttpStatusCode.OK, unbound.StatusCode);
        await RejectedAsync(deployment.Api, Request(bearer, proof.Proof("GET", ApiEndpoint, bearer)), "invalid_token");
    }
}
