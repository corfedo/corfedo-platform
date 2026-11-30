using System.Text;
using System.Text.Json;
using Corfedo.Identity.OAuth.ClientMetadata;

namespace Corfedo.Identity.Tests.OAuth.ClientMetadata;

[Trait("Category", "Unit")]
public sealed class ClientMetadataDocumentTests
{
    private const string ClientId = "https://agent.example/oauth/client.json";

    private static byte[] Json(params (string Name, object? Value)[] changes)
    {
        var document = new Dictionary<string, object?>
        {
            ["client_id"] = ClientId, ["client_name"] = "Example Agent",
            ["redirect_uris"] = new[] { "http://localhost/callback", "http://127.0.0.1/callback", "https://agent.example/callback", "com.example.agent:/callback" },
            ["token_endpoint_auth_method"] = "none"
        };
        foreach (var (name, value) in changes)
            if (value is null) document.Remove(name); else document[name] = value;
        return JsonSerializer.SerializeToUtf8Bytes(document);
    }

    [Fact]
    public void A_valid_document_defaults_to_the_code_grant_without_refresh_or_dpop()
    {
        var json = Json();
        var document = ClientMetadataDocument.Parse(json, ClientId, out var reason);

        Assert.Null(reason);
        Assert.Equal("Example Agent", document!.ClientName);
        Assert.Equal(4, document.RedirectUris.Count);
        Assert.False(document.RefreshToken);
        Assert.False(document.DpopBound);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(json)), document.Hash);
    }

    [Fact]
    public void Refresh_and_dpop_come_from_the_document()
    {
        var document = ClientMetadataDocument.Parse(Json(("grant_types", new[] { "authorization_code", "refresh_token" }), ("dpop_bound_access_tokens", true)),
            ClientId, out _);

        Assert.True(document!.RefreshToken);
        Assert.True(document.DpopBound);
    }

    public static TheoryData<string> PublicClients => new()
    {
        Encoding.UTF8.GetString(Json(("token_endpoint_auth_method", null))),
        Encoding.UTF8.GetString(Json(("token_endpoint_auth_method", null), ("token_endpoint_auth_methods_supported", new[] { "none" }))),
        Encoding.UTF8.GetString(Json(("token_endpoint_auth_methods_supported", new[] { "none" }))),
        Encoding.UTF8.GetString(Json(("token_endpoint_auth_method", null), ("token_endpoint_auth_methods_supported", new[] { "private_key_jwt", "none" }))),
        Encoding.UTF8.GetString(Json(("token_endpoint_auth_methods_supported", new[] { "private_key_jwt", "none" })))
    };

    // A document without either authentication property, or one that lists none among methods it also supports, is a public client.
    [Theory]
    [MemberData(nameof(PublicClients))]
    public void Documents_that_declare_none_or_no_method_are_public_clients(string json)
    {
        Assert.NotNull(ClientMetadataDocument.Parse(Encoding.UTF8.GetBytes(json), ClientId, out var reason));
        Assert.Null(reason);
    }

    public static TheoryData<string, string> Invalid => new()
    {
        { Encoding.UTF8.GetString(Json(("client_id", "https://agent.example/oauth/other.json"))), "client_id does not equal the document URL" },
        { Encoding.UTF8.GetString(Json(("client_name", null))), "client_name is required" },
        { Encoding.UTF8.GetString(Json(("client_secret", "s"))), "documents cannot carry secrets" },
        { Encoding.UTF8.GetString(Json(("client_secret_expires_at", 0))), "documents cannot carry secrets" },
        { Encoding.UTF8.GetString(Json(("token_endpoint_auth_method", "client_secret_basic"))), "documents cannot use shared-secret authentication" },
        { Encoding.UTF8.GetString(Json(("token_endpoint_auth_methods_supported", new[] { "none", "client_secret_post" }))), "documents cannot use shared-secret authentication" },
        { Encoding.UTF8.GetString(Json(("token_endpoint_auth_method", 1))), "token_endpoint_auth_method must be a string" },
        { Encoding.UTF8.GetString(Json(("token_endpoint_auth_methods_supported", Array.Empty<string>()))), "token_endpoint_auth_methods_supported must be a non-empty array of strings" },
        { Encoding.UTF8.GetString(Json(("token_endpoint_auth_methods_supported", "none"))), "token_endpoint_auth_methods_supported must be a non-empty array of strings" },
        { Encoding.UTF8.GetString(Json(("token_endpoint_auth_methods_supported", new[] { "private_key_jwt" }))), "token_endpoint_auth_method is not in token_endpoint_auth_methods_supported" },
        { Encoding.UTF8.GetString(Json(("token_endpoint_auth_method", "private_key_jwt"))), "the document declares no supported token endpoint authentication method" },
        { Encoding.UTF8.GetString(Json(("token_endpoint_auth_method", null), ("token_endpoint_auth_methods_supported", new[] { "private_key_jwt" }))), "the document declares no supported token endpoint authentication method" },
        { Encoding.UTF8.GetString(Json(("jwks", new { keys = Array.Empty<object>() }), ("jwks_uri", "https://agent.example/jwks.json"))), "jwks and jwks_uri cannot both be present" },
        { Encoding.UTF8.GetString(Json(("redirect_uris", Array.Empty<string>()))), "redirect_uris are missing or not allowed" },
        { Encoding.UTF8.GetString(Json(("redirect_uris", "http://localhost/callback"))), "redirect_uris are missing or not allowed" },
        { Encoding.UTF8.GetString(Json(("redirect_uris", new[] { "http://localhost/*" }))), "redirect_uris are missing or not allowed" },
        { Encoding.UTF8.GetString(Json(("redirect_uris", new[] { "http://agent.example/callback" }))), "redirect_uris are missing or not allowed" },
        { Encoding.UTF8.GetString(Json(("redirect_uris", new[] { "https://agent.example/callback#x" }))), "redirect_uris are missing or not allowed" },
        { Encoding.UTF8.GetString(Json(("redirect_uris", new[] { "agent:/callback" }))), "redirect_uris are missing or not allowed" },
        { Encoding.UTF8.GetString(Json(("redirect_uris", Enumerable.Range(0, 9).Select(x => $"https://agent.example/{x}").ToArray()))), "redirect_uris are missing or not allowed" },
        { Encoding.UTF8.GetString(Json(("grant_types", new[] { "client_credentials" }))), "the authorization_code grant is required" },
        { Encoding.UTF8.GetString(Json(("response_types", new[] { "token" }))), "the code response type is required" },
        { Encoding.UTF8.GetString(Json(("dpop_bound_access_tokens", "yes"))), "dpop_bound_access_tokens must be a boolean" },
        { "[]", "not a JSON object" },
        { "{", "not valid JSON" }
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Invalid_documents_are_rejected_with_a_reason(string json, string expected)
    {
        Assert.Null(ClientMetadataDocument.Parse(Encoding.UTF8.GetBytes(json), ClientId, out var reason));
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void A_document_for_an_identifier_that_is_not_a_metadata_url_is_rejected()
    {
        Assert.Null(ClientMetadataDocument.Parse(Json(("client_id", "https://agent.example/")), "https://agent.example/", out var reason));
        Assert.Equal("the client identifier is not a client metadata URL", reason);
    }
}
