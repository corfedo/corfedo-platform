using System.Net;
using System.Text.Json;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.OAuth.ClientMetadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.Tests.OAuth.ClientMetadata;

[Trait("Category", "Integration")]
public sealed class ClientMetadataResolutionTests : IAsyncLifetime
{
    // The upstream sign-in of the test issuer: its challenge sends the browser to this path with the return path.
    private OAuthWorld _world = null!;
    private ClientMetadataDocumentServer _documents = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _browser = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        _documents = await ClientMetadataDocumentServer.StartAsync();
        _issuer = await StartIssuerAsync();
        _browser = _issuer.Client();
        _client = _issuer.Client();
        await _issuer.SignInAsync(_browser);
    }

    public async ValueTask DisposeAsync() { _browser.Dispose(); _client.Dispose(); await _world.DisposeAsync(); await _documents.DisposeAsync(); }

    // Documents come from the loopback document server under its own certificate authority, with generous limits unless a test sets its own; the
    // private-network documents and the additional root are development-only settings.
    private Task<IssuerServer> StartIssuerAsync(IReadOnlyDictionary<string, string>? limits = null, bool allowPrivateNetwork = true) =>
        _world.StartIssuerAsync(configuration: IssuerConfiguration(limits, allowPrivateNetwork), overrides: TrustDocuments, development: true);

    private static Dictionary<string, string?> IssuerConfiguration(IReadOnlyDictionary<string, string>? limits = null, bool allowPrivateNetwork = true)
    {
        var configuration = new Dictionary<string, string?>(OAuthWorld.ClientMetadataDocuments)
        {
            ["Identity:OAuth:ClientMetadata:AllowPrivateNetwork"] = allowPrivateNetwork ? "true" : "false",
            ["Identity:OAuth:ClientMetadata:FetchTimeout"] = "00:00:02", ["Identity:OAuth:ClientMetadata:FetchesPerHostPerMinute"] = "1000",
            ["Identity:OAuth:ClientMetadata:NewClientsPerSourcePerHour"] = "1000", ["Identity:OAuth:ClientMetadata:NewClientsPerHour"] = "1000"
        };
        foreach (var (name, value) in limits ?? new Dictionary<string, string>()) configuration["Identity:OAuth:ClientMetadata:" + name] = value;
        return configuration;
    }

    private void TrustDocuments(Microsoft.Extensions.Hosting.IHostApplicationBuilder builder) => OAuthWorld.TrustDocuments(builder, _documents.Certificate);

    private static Dictionary<string, object> Document(string clientId, params (string Name, object Value)[] changes)
    {
        var document = new Dictionary<string, object>
        {
            ["client_id"] = clientId, ["client_name"] = "Example Agent", ["redirect_uris"] = new[] { "http://localhost/callback", "http://127.0.0.1/callback" },
            ["grant_types"] = new[] { "authorization_code", "refresh_token" }, ["response_types"] = new[] { "code" }, ["token_endpoint_auth_method"] = "none"
        };
        foreach (var (name, value) in changes) document[name] = value;
        return document;
    }

    private string Publish(string name, params (string Name, object Value)[] changes)
    {
        var clientId = _documents.Url(name);
        _documents.Serve(name, Document(clientId, changes));
        return clientId;
    }

    private async Task<(AuthorizationStart Start, string Code)> AuthorizeAsync(string clientId, HttpClient? browser = null)
    {
        browser ??= _browser;
        var start = await OAuthClient.BeginAsync(browser, clientId: clientId);
        Assert.True(start.Page.StatusCode == HttpStatusCode.OK, start.Html);
        using var response = await OAuthClient.SubmitAsync(browser, start);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return (start, OAuthClient.Code(response)!);
    }

    private static void AssertRejectedWithoutRedirect(AuthorizationStart start, string why)
    {
        // invalid_client is answered with 401, every other error with 400.
        Assert.True(start.Page.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized, why + ": " + start.Page.StatusCode + " " + start.Html);
        Assert.Null(start.Page.Headers.Location);
    }

    [Fact]
    public async Task Discovery_advertises_client_metadata_documents_and_no_registration_endpoint()
    {
        using var response = await _client.GetAsync("/.well-known/oauth-authorization-server", TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(json.RootElement.GetProperty("client_id_metadata_document_supported").GetBoolean());
        Assert.False(json.RootElement.TryGetProperty("registration_endpoint", out _));
        Assert.Equal(["none", "private_key_jwt"], json.RootElement.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(x => x.GetString()).Order());
        Assert.Equal(["corfedo:ai:invoke", "corfedo:repositories:code:read", "corfedo:repositories:dependencies:read",
            "corfedo:repositories:security:read", "corfedo:tenant:contexts:read", "corfedo:tenant:contexts:write",
            "corfedo:tenant:workspace-contexts:write", "offline_access"],
            json.RootElement.GetProperty("scopes_supported").EnumerateArray().Select(x => x.GetString()).Order());
    }

    [Fact]
    public async Task A_document_client_authorizes_with_a_dynamic_loopback_port_exchanges_refreshes_and_stays_bound_to_its_client_id()
    {
        var clientId = Publish("agent");
        var (start, code) = await AuthorizeAsync(clientId);
        Assert.Contains("Example Agent", start.Html);
        Assert.Contains("Published by <strong>localhost</strong> and returns to <strong>localhost</strong>", start.Html);
        Assert.Contains("has not verified the publisher", start.Html);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        Assert.True(tokens.Succeeded, tokens.Error);
        Assert.Equal("Bearer", tokens.TokenType);
        Assert.Equal(clientId, new JsonWebToken(tokens.AccessToken).GetPayloadValue<string>("client_id"));
        var refreshed = await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        // The document is fetched once and reused within its cache lifetime.
        Assert.Equal(1, _documents.Requests("agent"));

        var other = Publish("other");
        await AuthorizeAsync(other);
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, refreshed.RefreshToken!, clientId: other)).Error);
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: clientId, redirect: "http://localhost:50123/elsewhere"), "unlisted path");
    }

    [Fact]
    public async Task Anonymous_browsers_sign_in_before_an_unknown_client_is_resolved()
    {
        var clientId = Publish("agent");
        using var browser = _issuer.Client();
        var start = await OAuthClient.BeginAsync(browser, clientId: clientId);

        Assert.Equal(HttpStatusCode.Redirect, start.Page.StatusCode);
        var login = start.Page.Headers.Location!;
        Assert.StartsWith(_world.Provider.Issuer + "/authorize?", login.AbsoluteUri);
        Assert.Equal(0, _documents.Requests("agent"));
        Assert.Equal(0, (await ApplicationAsync(clientId)).Count);
        // Without interaction the request fails at the issuer; the unverified redirect URI is never used.
        AssertRejectedWithoutRedirect(await BeginAsync(browser, start.Url + "&prompt=none"), "prompt=none");

        var returnPath = await _issuer.CompleteSignInAsync(browser, start.Page);
        Assert.Equal(start.Url, returnPath);
        var resumed = await BeginAsync(browser, returnPath);
        Assert.True(resumed.Page.StatusCode == HttpStatusCode.OK, resumed.Html);
        Assert.Contains("Authorize Example Agent", resumed.Html);
        Assert.Equal(1, _documents.Requests("agent"));
        Assert.Equal(1, (await ApplicationAsync(clientId)).Count);
    }

    [Fact]
    public async Task Anonymous_browsers_choose_among_several_connections_on_the_sign_in_page_for_unknown_and_stored_clients()
    {
        var clientId = Publish("agent");
        var second = await _world.StartProviderAsync();
        await using (var db = _world.Identity.SystemDb())
        {
            _world.Identity.AddConnection(db, _world.Identity.Tenant, second.Issuer, second.ClientId, name: "Second provider");
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var issuer = await StartIssuerAsync();
        using var browser = issuer.Client();

        // An unknown client is named by its client ID URL's host; nothing is fetched before the sign-in.
        var start = await OAuthClient.BeginAsync(browser, clientId: clientId);
        var choice = await SignInChoiceAsync(browser, start.Page);
        Assert.Contains("Sign in to A", choice);
        Assert.Contains("An app from localhost wants to connect to this workspace.", choice);
        Assert.Contains(">Second provider</a>", choice);
        Assert.Equal(0, _documents.Requests("agent"));
        using var challenge = await browser.GetAsync(ChoiceUrl(choice, "Sign in"), TestContext.Current.CancellationToken);
        var returnPath = await issuer.CompleteSignInAsync(browser, challenge);
        Assert.Equal(start.Url, returnPath);
        var resumed = await BeginAsync(browser, returnPath);
        Assert.True(resumed.Page.StatusCode == HttpStatusCode.OK, resumed.Html);
        Assert.Contains("Authorize Example Agent", resumed.Html);

        // A stored client reaches the authorization page, which sends the browser to the same choice with the client's registered name.
        using var other = issuer.Client();
        var stored = await OAuthClient.BeginAsync(other, clientId: clientId);
        Assert.Contains("request_uri=", stored.Url);
        Assert.Contains("Example Agent wants to connect to this workspace.", await SignInChoiceAsync(other, stored.Page));

        // The page returns only to the authorization endpoint.
        foreach (var target in new[] { "/web-api/settings", "//attacker.example/oauth/authorize?client_id=x", "https://attacker.example/oauth/authorize?x=1" })
        {
            using var refused = await other.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize/sign-in", "returnUrl", target), TestContext.Current.CancellationToken);
            var body = await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("This sign-in link is not valid.", body);
            Assert.DoesNotContain("corfedo_login", body);
        }
    }

    // Follows the redirect to the sign-in page and returns the page.
    private static async Task<string> SignInChoiceAsync(HttpClient browser, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.OriginalString;
        Assert.StartsWith("/oauth/authorize/sign-in?returnUrl=", location);
        using var page = await browser.GetAsync(location, TestContext.Current.CancellationToken);
        var html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(page.StatusCode == HttpStatusCode.OK, html);
        return html;
    }

    private static string ChoiceUrl(string html, string connection) => WebUtility.HtmlDecode(
        System.Text.RegularExpressions.Regex.Match(html, $"href=\"([^\"]+)\">{connection}</a>").Groups[1].Value);

    [Fact]
    public async Task A_long_request_is_cached_so_the_upstream_sign_in_returns_to_a_short_address_and_completes_once()
    {
        var clientId = Publish("agent");
        await AuthorizeAsync(clientId);
        using var browser = _issuer.Client();
        var state = new string('s', 2100);
        var start = await OAuthClient.BeginAsync(browser, clientId: clientId, state: state);
        Assert.True(start.Url.Length < 300, start.Url);
        Assert.Contains("request_uri=", start.Url);
        Assert.Equal(HttpStatusCode.Redirect, start.Page.StatusCode);
        var returnPath = await _issuer.CompleteSignInAsync(browser, start.Page);
        Assert.Equal(start.Url, returnPath);
        var resumed = await BeginAsync(browser, returnPath);
        Assert.True(resumed.Page.StatusCode == HttpStatusCode.OK, resumed.Html);
        var form = start with { Page = resumed.Page, Html = resumed.Html };
        // The form carries the cached request's reference, not its parameters.
        var fields = OAuthClient.HiddenFields(form.Html);
        Assert.Contains("request_uri", fields.Keys);
        Assert.DoesNotContain(fields.Keys, x => x is "state" or "scope" or "redirect_uri" or "code_challenge");
        using var authorized = await OAuthClient.SubmitAsync(browser, form);
        Assert.Equal(state, OAuthClient.Parameter(authorized, "state"));
        var tokens = await OAuthClient.ExchangeAsync(_client, OAuthClient.Code(authorized)!, start.Verifier, clientId: clientId);
        Assert.True(tokens.Succeeded, tokens.Error);
        // The cached request is redeemed with the authorization.
        using var replayed = await OAuthClient.SubmitAsync(browser, form);
        Assert.Null(OAuthClient.Code(replayed));
    }

    [Fact]
    public async Task An_unknown_client_whose_request_is_too_long_to_return_to_is_refused_without_a_server_error()
    {
        var clientId = Publish("agent");
        using var browser = _issuer.Client();
        var start = await OAuthClient.BeginAsync(browser, clientId: clientId, state: new string('s', 2100));
        AssertRejectedWithoutRedirect(start, "return path too long");
        Assert.Equal(0, _documents.Requests("agent"));
    }

    [Fact]
    public async Task An_invalid_document_after_sign_in_shows_an_error_without_redirecting_or_writing_a_row()
    {
        var clientId = Publish("agent", ("token_endpoint_auth_method", "client_secret_basic"));
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: clientId), "invalid document");
        Assert.Equal(1, _documents.Requests("agent"));
        Assert.Equal(0, (await ApplicationAsync(clientId)).Count);
    }

    [Fact]
    public async Task The_token_endpoint_rejects_unknown_client_ids_before_any_fetch_or_write()
    {
        var clientId = Publish("unknown");
        Assert.Equal("invalid_client", (await OAuthClient.ExchangeAsync(_client, "code", "verifier", clientId: clientId)).Error);
        Assert.Equal("invalid_client", (await OAuthClient.RefreshAsync(_client, "refresh", clientId: clientId)).Error);
        Assert.Equal(0, _documents.Requests("unknown"));
        Assert.Equal(0, (await ApplicationAsync(clientId)).Count);
    }

    [Fact]
    public async Task Dpop_bound_documents_require_the_proof_binding_and_others_receive_bearer_tokens()
    {
        var clientId = Publish("cli", ("dpop_bound_access_tokens", true));
        using var key = new DpopKey();
        var (start, code) = await AuthorizeAsync(clientId);
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId)).Error);
        (start, code) = await AuthorizeAsync(clientId);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId, proofKey: key);
        Assert.True(tokens.Succeeded, tokens.Error);
        Assert.Equal("DPoP", tokens.TokenType);
        Assert.Contains(key.Thumbprint, new JsonWebToken(tokens.AccessToken).GetPayloadValue<JsonElement>("cnf").GetRawText());
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Error);
        using var otherKey = new DpopKey();
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId, proofKey: otherKey)).Error);
        var refreshed = await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId, proofKey: key);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        Assert.Equal("DPoP", refreshed.TokenType);
    }

    [Fact]
    public async Task Invalid_documents_and_client_identifiers_are_rejected_without_redirecting()
    {
        var cases = new List<(string ClientId, string Why)>
        {
            (Publish("mismatch", ("client_id", "https://localhost/other.json")), "client_id mismatch"),
            (Publish("secret", ("token_endpoint_auth_method", "client_secret_basic")), "shared-secret method"),
            (Publish("carries-secret", ("client_secret", "s")), "client_secret"),
            (Publish("wildcard", ("redirect_uris", new[] { "http://localhost/*" })), "wildcard redirect"),
            (Publish("plain-http", ("redirect_uris", new[] { "http://agent.example/callback" })), "non-loopback http redirect"),
            (Publish("no-redirect", ("redirect_uris", Array.Empty<string>())), "no redirect"),
            (Publish("dpop-text", ("dpop_bound_access_tokens", "yes")), "non-boolean dpop"),
            (_documents.Url("agent") + "#fragment", "fragment"),
            (_documents.Url("../agent"), "dot segment"),
            (_documents.Url("agent").Replace("https://", "https://user@"), "userinfo")
        };
        foreach (var (clientId, why) in cases)
        {
            var start = await OAuthClient.BeginAsync(_browser, clientId: clientId);
            AssertRejectedWithoutRedirect(start, why);
            Assert.True(start.Html.Contains("invalid_client", StringComparison.Ordinal), why + ": " + start.Html);
        }
        // A redirect URI the document does not list; a listed portless loopback URI admits any port.
        var listed = Publish("listed", ("redirect_uris", new[] { "http://127.0.0.1/callback" }));
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: listed, redirect: "http://localhost:50123/callback"), "unlisted host");
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: listed, redirect: "http://127.0.0.1:50123/callback")).Page.StatusCode);
        // A listed loopback port does not fix the port either.
        var fixedPort = Publish("fixed-port", ("redirect_uris", new[] { "http://127.0.0.1:33418/" }));
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: fixedPort, redirect: "http://127.0.0.1:33418/")).Page.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: fixedPort, redirect: "http://127.0.0.1:50123/")).Page.StatusCode);
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: fixedPort, redirect: "http://127.0.0.1:33418/other"), "unlisted path on a listed port");
    }

    [Fact]
    public async Task Client_identifiers_on_the_installations_own_hosts_are_rejected_before_any_fetch()
    {
        // Workspace resources and issuers, the finder, and a workspace label no workspace has yet.
        string[] clientIds = [OAuthWorld.McpUri.AbsoluteUri, OAuthWorld.ApiUri.AbsoluteUri, new Uri(OAuthWorld.OtherIssuerUri, "client.json").AbsoluteUri,
            new Uri(OAuthWorld.Hosting.FinderOrigin!, "client.json").AbsoluteUri, $"https://not-yet-a-workspace.{OAuthWorld.BaseDomain}/client.json"];
        foreach (var clientId in clientIds)
        {
            var start = await OAuthClient.BeginAsync(_browser, clientId: clientId);
            AssertRejectedWithoutRedirect(start, clientId);
            Assert.Contains("invalid_client", start.Html);
            Assert.Contains("names a host of this installation", start.Html);
            Assert.Equal(0, (await ApplicationAsync(clientId)).Count);
        }
    }

    [Fact]
    public async Task Strict_issuers_refuse_documents_on_private_addresses_without_fetching()
    {
        var clientId = Publish("strict");
        var strict = await StartIssuerAsync(allowPrivateNetwork: false);
        using var browser = strict.Client();
        await strict.SignInAsync(browser);
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(browser, clientId: clientId), "loopback document");
        Assert.Equal(0, _documents.Requests("strict"));
    }

    [Fact]
    public async Task Failures_are_not_cached_and_documents_are_refetched_after_their_cache_lifetime()
    {
        var clientId = _documents.Url("changing");
        _documents.Serve("changing", context => { context.Response.StatusCode = 503; return Task.CompletedTask; });
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: clientId), "unavailable");
        _documents.Serve("changing", Document(clientId), maxAge: 0);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: clientId)).Page.StatusCode);

        // The document drops a redirect URI; once its cache lifetime ends the issuer refetches and enforces the new list.
        _documents.Serve("changing", Document(clientId, ("redirect_uris", new[] { "http://127.0.0.1/callback" })));
        await ExpireAsync(clientId);
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: clientId), "removed redirect");
        Assert.Equal(3, _documents.Requests("changing"));
    }

    [Fact]
    public async Task Simultaneous_first_uses_of_a_client_id_create_one_application_and_both_succeed()
    {
        var clientId = Publish("first");
        // Both fetches are held until both requests have reached the document host, so both materialize concurrently.
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var document = JsonSerializer.Serialize(Document(clientId));
        _documents.Serve("first", async context =>
        {
            if (Interlocked.Increment(ref arrived) == 2) both.SetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(1));
            context.Response.ContentType = "application/json";
            context.Response.Headers.CacheControl = "max-age=300";
            await context.Response.WriteAsync(document);
        });
        using var second = _issuer.Client();
        await _issuer.SignInAsync(second);
        var starts = await Task.WhenAll(OAuthClient.BeginAsync(_browser, clientId: clientId), OAuthClient.BeginAsync(second, clientId: clientId));
        Assert.All(starts, start => Assert.True(start.Page.StatusCode == HttpStatusCode.OK, start.Html));
        Assert.Equal(2, _documents.Requests("first"));
        Assert.Equal(1, (await ApplicationAsync(clientId)).Count);
    }

    [Fact]
    public async Task An_older_fetch_from_another_issuer_never_overwrites_a_newer_document()
    {
        var clientId = Publish("refreshed");
        await AuthorizeAsync(clientId);
        var other = await StartIssuerAsync();
        using var otherBrowser = other.Client();
        await other.SignInAsync(otherBrowser);
        await ExpireAsync(clientId);

        // The first refetch is answered with the older document only after a later refetch on the other issuer has stored a newer one.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _documents.Serve("refreshed", async context =>
        {
            var older = Interlocked.Increment(ref calls) == 1;
            if (older) { held.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(1)); }
            context.Response.ContentType = "application/json";
            context.Response.Headers.CacheControl = "max-age=300";
            await context.Response.WriteAsync(JsonSerializer.Serialize(Document(clientId, ("client_name", older ? "Older Agent" : "Newer Agent"))));
        });
        var first = OAuthClient.BeginAsync(_browser, clientId: clientId);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var newer = await OAuthClient.BeginAsync(otherBrowser, clientId: clientId);
        Assert.True(newer.Page.StatusCode == HttpStatusCode.OK, newer.Html);
        var stored = await ApplicationAsync(clientId);
        release.SetResult();
        var older = await first;
        Assert.True(older.Page.StatusCode == HttpStatusCode.OK, older.Html);
        Assert.Contains("Newer Agent", older.Html);
        var final = await ApplicationAsync(clientId);
        Assert.Equal(("Newer Agent", stored.FetchedAt), (final.Name, final.FetchedAt));
    }

    [Fact]
    public async Task A_removed_redirect_uri_fails_new_authorizations_and_issued_codes_keep_their_uri()
    {
        var clientId = Publish("redirects");
        var (start, code) = await AuthorizeAsync(clientId);
        _documents.Serve("redirects", Document(clientId, ("redirect_uris", new[] { "http://127.0.0.1/callback" })));
        await ExpireAsync(clientId);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        Assert.True(tokens.Succeeded, tokens.Error);
        Assert.Equal(2, _documents.Requests("redirects"));
        Assert.True((await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Succeeded);
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: clientId), "removed redirect");
    }

    [Fact]
    public async Task Enabling_dpop_in_the_document_fails_exchange_and_refresh_of_bearer_grants()
    {
        var clientId = Publish("enables-dpop");
        var (start, code) = await AuthorizeAsync(clientId);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        Assert.Equal("Bearer", tokens.TokenType);
        var (pendingStart, pendingCode) = await AuthorizeAsync(clientId);
        _documents.Serve("enables-dpop", Document(clientId, ("dpop_bound_access_tokens", true)));
        await ExpireAsync(clientId);
        using var key = new DpopKey();
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Error);
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId, proofKey: key)).Error);
        Assert.Equal("invalid_grant", (await OAuthClient.ExchangeAsync(_client, pendingCode, pendingStart.Verifier, clientId: clientId, proofKey: key)).Error);
        // A new authorization under the current document receives a bound token.
        (start, code) = await AuthorizeAsync(clientId);
        Assert.Equal("DPoP", (await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId, proofKey: key)).TokenType);
    }

    [Fact]
    public async Task Disabling_dpop_in_the_document_keeps_existing_grants_bound()
    {
        var clientId = Publish("disables-dpop", ("dpop_bound_access_tokens", true));
        using var key = new DpopKey();
        var (start, code) = await AuthorizeAsync(clientId);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId, proofKey: key);
        Assert.Equal("DPoP", tokens.TokenType);
        var (pendingStart, pendingCode) = await AuthorizeAsync(clientId);
        _documents.Serve("disables-dpop", Document(clientId));
        await ExpireAsync(clientId);
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Error);
        var refreshed = await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId, proofKey: key);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        Assert.Equal("DPoP", refreshed.TokenType);
        // A code issued while the document required DPoP still needs a proof.
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.ExchangeAsync(_client, pendingCode, pendingStart.Verifier, clientId: clientId)).Error);
        Assert.Equal("DPoP", (await OAuthClient.ExchangeAsync(_client, pendingCode, pendingStart.Verifier, clientId: clientId, proofKey: key)).TokenType);
        (start, code) = await AuthorizeAsync(clientId);
        Assert.Equal("Bearer", (await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId)).TokenType);
    }

    [Fact]
    public async Task Grants_without_a_pinned_profile_fail_closed()
    {
        var clientId = Publish("unpinned");
        var (start, code) = await AuthorizeAsync(clientId);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        Assert.True(tokens.Succeeded, tokens.Error);
        var (pendingStart, pendingCode) = await AuthorizeAsync(clientId);
        await using (var db = _world.Identity.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE oauth.authorizations SET \"Properties\" = (\"Properties\"::jsonb - 'cimd_profile')::text WHERE \"ApplicationId\" = (SELECT \"Id\" FROM oauth.applications WHERE \"ClientId\" = {clientId})",
                TestContext.Current.CancellationToken);
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Error);
        Assert.Equal("invalid_grant", (await OAuthClient.ExchangeAsync(_client, pendingCode, pendingStart.Verifier, clientId: clientId)).Error);
    }

    [Fact]
    public async Task A_confidential_registration_requires_client_authentication_before_the_grant_is_evaluated()
    {
        var clientId = Publish("method");
        var (start, code) = await AuthorizeAsync(clientId);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        var (pendingStart, pendingCode) = await AuthorizeAsync(clientId);
        // Documents naming private_key_jwt are not accepted yet, so the registration change is made on the materialized row; the framework
        // then requires client authentication before the profile comparison runs.
        await using (var db = _world.Identity.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE oauth.applications SET \"ClientType\" = 'confidential' WHERE \"ClientId\" = {clientId}",
                TestContext.Current.CancellationToken);
        Assert.Equal("invalid_client", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Error);
        Assert.Equal("invalid_client", (await OAuthClient.ExchangeAsync(_client, pendingCode, pendingStart.Verifier, clientId: clientId)).Error);
    }

    [Fact]
    public async Task The_token_endpoint_uses_the_last_valid_document_for_a_bounded_time_when_refetching_fails()
    {
        var clientId = Publish("outage");
        var (start, code) = await AuthorizeAsync(clientId);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        var stored = await ApplicationAsync(clientId);
        _documents.Serve("outage", context => { context.Response.StatusCode = 503; return Task.CompletedTask; });
        await ExpireAsync(clientId);
        // Inside the window refresh continues on the stored row, which is not updated; failures are not cached, so each request refetches.
        var refreshed = await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        refreshed = await OAuthClient.RefreshAsync(_client, refreshed.RefreshToken!, clientId: clientId);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        Assert.Equal(3, _documents.Requests("outage"));
        Assert.Equal(stored, await ApplicationAsync(clientId));
        // The authorization endpoint never uses a stale document.
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: clientId), "stale document");
        // After the window, measured from the last valid fetch, refresh fails.
        await SetFetchedAtAsync(clientId, DateTimeOffset.UtcNow - TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1));
        Assert.Equal("invalid_client", (await OAuthClient.RefreshAsync(_client, refreshed.RefreshToken!, clientId: clientId)).Error);
        await SetFetchedAtAsync(clientId, DateTimeOffset.UtcNow - TimeSpan.FromHours(23));
        Assert.True((await OAuthClient.RefreshAsync(_client, refreshed.RefreshToken!, clientId: clientId)).Succeeded);
    }

    [Fact]
    public async Task A_document_that_becomes_invalid_is_never_used_and_counts_as_a_fetch_failure()
    {
        var clientId = Publish("invalidated");
        var (start, code) = await AuthorizeAsync(clientId);
        var (pendingStart, pendingCode) = await AuthorizeAsync(clientId);
        var stored = await ApplicationAsync(clientId);
        // Self-asserted changes in an invalid document (a new name, a key-based method, an added redirect) must not reach the row.
        _documents.Serve("invalidated", Document(clientId, ("client_name", "Changed Agent"), ("token_endpoint_auth_method", "private_key_jwt"),
            ("redirect_uris", new[] { "http://localhost/callback", "https://attacker.example/callback" })));
        await ExpireAsync(clientId);
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: clientId, redirect: "https://attacker.example/callback"), "added redirect");
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: clientId), "invalid document");
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        Assert.True(tokens.Succeeded, tokens.Error);
        Assert.Equal(stored, await ApplicationAsync(clientId));
        await SetFetchedAtAsync(clientId, DateTimeOffset.UtcNow - TimeSpan.FromHours(25));
        Assert.Equal("invalid_client", (await OAuthClient.ExchangeAsync(_client, pendingCode, pendingStart.Verifier, clientId: clientId)).Error);
        Assert.Equal("invalid_client", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Error);
        // A valid document again restores the client.
        _documents.Serve("invalidated", Document(clientId));
        Assert.True((await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Succeeded);
    }

    [Fact]
    public async Task A_document_that_names_another_client_id_revokes_the_clients_connections_at_once()
    {
        var clientId = Publish("moved");
        var (start, code) = await AuthorizeAsync(clientId);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        var (pendingStart, pendingCode) = await AuthorizeAsync(clientId);
        var unrelated = Publish("unrelated");
        var (unrelatedStart, unrelatedCode) = await AuthorizeAsync(unrelated);
        var unrelatedTokens = await OAuthClient.ExchangeAsync(_client, unrelatedCode, unrelatedStart.Verifier, clientId: unrelated);
        _documents.Serve("moved", Document(clientId, ("client_id", _documents.Url("elsewhere"))));
        await ExpireAsync(clientId);

        // No staleness window: the refresh is refused and every connection of the client ends, the pending code's included.
        Assert.Equal("invalid_client", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Error);
        _documents.Serve("moved", Document(clientId));
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Error);
        Assert.Equal("invalid_grant", (await OAuthClient.ExchangeAsync(_client, pendingCode, pendingStart.Verifier, clientId: clientId)).Error);
        Assert.True((await OAuthClient.RefreshAsync(_client, unrelatedTokens.RefreshToken!, clientId: unrelated)).Succeeded);
        await using (var db = _world.Identity.SystemDb())
        {
            var revoked = await db.AuditEvents.IgnoreQueryFilters().AsNoTracking().Where(x => x.Action == "oauth.connection.revoked")
                .Select(x => new { x.TenantId, x.ActorId, x.Detail }).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, revoked.Count);
            Assert.All(revoked, x => Assert.Equal((_world.Identity.Tenant, _world.SystemActor, "client_id_mismatch"),
                (x.TenantId!.Value, x.ActorId, Detail(x.Detail).GetProperty("cause").GetString())));
        }
        // People authorize the client again once its document is valid.
        var (again, againCode) = await AuthorizeAsync(clientId);
        Assert.True((await OAuthClient.ExchangeAsync(_client, againCode, again.Verifier, clientId: clientId)).Succeeded);
    }

    [Fact]
    public async Task The_per_host_fetch_limit_refuses_without_fetching()
    {
        var limited = await StartIssuerAsync(new Dictionary<string, string> { ["FetchesPerHostPerMinute"] = "2" });
        using var browser = limited.Client();
        await limited.SignInAsync(browser);
        foreach (var name in new[] { "host-1", "host-2" })
            Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(browser, clientId: Publish(name))).Page.StatusCode);
        var refused = Publish("host-3");
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(browser, clientId: refused), "host limit");
        Assert.Equal(0, _documents.Requests("host-3"));
        Assert.Equal(0, (await ApplicationAsync(refused)).Count);
    }

    [Fact]
    public async Task New_client_limits_per_source_and_per_issuer_refuse_before_any_fetch_or_row_write()
    {
        var limited = await StartIssuerAsync(new Dictionary<string, string> { ["NewClientsPerSourcePerHour"] = "2", ["NewClientsPerHour"] = "3" });
        async Task<HttpClient> BrowserAsync(string address)
        {
            var browser = limited.Client();
            browser.DefaultRequestHeaders.Add("X-Forwarded-For", address);
            await limited.SignInAsync(browser);
            return browser;
        }
        using var first = await BrowserAsync("203.0.113.10");
        using var second = await BrowserAsync("203.0.113.20");
        var known = Publish("new-1");
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(first, clientId: known)).Page.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(first, clientId: Publish("new-2"))).Page.StatusCode);
        await RefusedAsync(first, "new-3");
        // Clients with a row are not new, whatever their cache state.
        await ExpireAsync(known);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(first, clientId: known)).Page.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(second, clientId: Publish("new-4"))).Page.StatusCode);
        await RefusedAsync(second, "new-5");
    }

    [Fact]
    public async Task The_installation_wide_new_client_bound_holds_across_issuer_instances()
    {
        var a = await StartIssuerAsync(new Dictionary<string, string> { ["NewClientsPerInstallationPerHour"] = "2" });
        var b = await StartIssuerAsync(new Dictionary<string, string> { ["NewClientsPerInstallationPerHour"] = "2" });
        using var browserA = a.Client();
        using var browserB = b.Client();
        await a.SignInAsync(browserA);
        await b.SignInAsync(browserB);

        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(browserA, clientId: Publish("window-1"))).Page.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(browserB, clientId: Publish("window-2"))).Page.StatusCode);
        await RefusedAsync(browserA, "window-3");
        await RefusedAsync(browserB, "window-4");
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(2, (await db.ClientRegistrationWindows.IgnoreQueryFilters().AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).Count);
    }

    [Fact]
    public async Task Maintenance_retires_unreferenced_unused_applications_and_past_windows_and_keeps_referenced_ones()
    {
        var unused = Publish("unused");
        var recent = Publish("recent");
        var consented = Publish("consented");
        var authorized = Publish("authorized");
        var exchanged = Publish("exchanged");
        foreach (var clientId in new[] { unused, recent, consented })
            Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: clientId)).Page.StatusCode);
        await AuthorizeAsync(authorized);
        var (start, code) = await AuthorizeAsync(exchanged);
        Assert.True((await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: exchanged)).Succeeded);
        await using (var db = _world.Identity.SystemDb())
        {
            db.ClientConsents.Add(new() { ConsentId = Guid.NewGuid(), TenantId = _world.Identity.Tenant, ActorId = _world.Identity.Actor, ClientId = consented,
                Resource = OAuthWorld.ApiUri.AbsoluteUri, Capabilities = ["corfedo:repositories:code:read"], GrantedAt = DateTimeOffset.UtcNow });
            db.ClientRegistrationWindows.Add(new() { WindowStart = DateTimeOffset.UtcNow.AddHours(-3), Count = 5 });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var old = DateTimeOffset.UtcNow - TimeSpan.FromDays(31);
        foreach (var clientId in new[] { unused, consented, authorized, exchanged }) await SetFetchedAtAsync(clientId, old);
        await SetFetchedAtAsync(recent, DateTimeOffset.UtcNow - TimeSpan.FromDays(29));

        // Cached authorization requests do not keep a client and are deleted once expired.
        await using (var db = _world.Identity.SystemDb())
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE oauth.tokens SET \"ExpirationDate\" = now() - interval '1 minute' WHERE \"Type\" = 'urn:openiddict:params:oauth:token-type:request_token'",
                TestContext.Current.CancellationToken);
        var result = await _world.IssuerServicesAsync(services => services.GetRequiredService<Corfedo.Identity.OAuth.Issuer.OAuthMaintenance>()
            .RunAsync(TestContext.Current.CancellationToken), IssuerConfiguration(), overrides: TrustDocuments, development: true);
        Assert.True(result.Complete);
        Assert.Equal(5, result.RequestsRemoved);
        Assert.Equal(1, result.ClientsRetired);
        Assert.Equal(0, (await ApplicationAsync(unused)).Count);
        foreach (var clientId in new[] { recent, consented, authorized, exchanged }) Assert.Equal(1, (await ApplicationAsync(clientId)).Count);
        // Only the current window, which counted the five new clients above, remains.
        await using (var db = _world.Identity.SystemDb())
        {
            var windows = await db.ClientRegistrationWindows.IgnoreQueryFilters().AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
            Assert.True(windows is [{ Count: 5 } current] && current.WindowStart > DateTimeOffset.UtcNow.AddHours(-1));
        }
        // A retired client resolves again on its next use.
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: unused)).Page.StatusCode);
        Assert.Equal(1, (await ApplicationAsync(unused)).Count);
    }

    [Fact]
    public async Task Resolution_records_metrics_and_audits_materialization_document_changes_and_policy_denials()
    {
        var measurements = new System.Collections.Concurrent.ConcurrentQueue<(string Name, long Value, string? Reason)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Meter.Name == ClientMetadataMetrics.MeterName) meter.EnableMeasurementEvents(instrument); };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? reason = null;
            foreach (var tag in tags) if (tag.Key == "reason") reason = (string?)tag.Value;
            measurements.Enqueue((instrument.Name, value, reason));
        });
        listener.Start();
        long Total(string name, string? reason = null) => measurements.Where(x => x.Name == "corfedo.client_metadata." + name && (reason is null || x.Reason == reason)).Sum(x => x.Value);

        var clientId = Publish("audited");
        await AuthorizeAsync(clientId);
        _documents.Serve("audited", Document(clientId, ("client_name", "Renamed Agent")));
        await ExpireAsync(clientId);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: clientId)).Page.StatusCode);
        // A refetch of an unchanged document is not a change.
        await ExpireAsync(clientId);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: clientId)).Page.StatusCode);
        var unavailable = _documents.Url("unavailable");
        _documents.Serve("unavailable", context => { context.Response.StatusCode = 503; return Task.CompletedTask; });
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: unavailable), "unavailable");
        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => { policy.McpClients = McpClientMode.Selected; policy.SelectedMcpClients = ["claude-code"]; });
        await RefusedAsync(_browser, "unselected", OAuthWorld.McpUri);
        using (var anonymous = _issuer.Client()) await RefusedAsync(anonymous, "anonymous", OAuthWorld.McpUri);

        listener.RecordObservableInstruments();
        Assert.Equal(1, Total("created"));
        Assert.Equal(4, Total("cache_misses"));
        Assert.Equal(4, Total("fetches"));
        Assert.Equal(1, Total("failures", "status"));
        await using (var db = _world.Identity.SystemDb())
        {
            var events = await db.AuditEvents.IgnoreQueryFilters().AsNoTracking().Where(x => x.Action.StartsWith("oauth.client."))
                .OrderBy(x => x.CreatedAt).Select(x => new { x.Action, x.SubjectKey, x.TenantId, x.Detail, x.ActorId, x.CredentialKind })
                .ToListAsync(TestContext.Current.CancellationToken);
            var hashes = events.Where(x => x.SubjectKey == clientId).Select(x => Detail(x.Detail).GetProperty("hash").GetString()).ToArray();
            Assert.Equal(["oauth.client.resolved", "oauth.client.document_changed"], events.Where(x => x.SubjectKey == clientId).Select(x => x.Action));
            Assert.All(hashes, hash => Assert.Equal(64, hash!.Length));
            Assert.NotEqual(hashes[0], hashes[1]);
            var denied = events.Single(x => x.SubjectKey == _documents.Url("unselected"));
            Assert.Equal(("oauth.client.not_allowed", (Guid?)null, AuditCredentialKind.Session), (denied.Action, denied.TenantId, denied.CredentialKind));
            Assert.Equal((_world.Identity.Tenant.ToString("D"), OAuthWorld.McpUri.AbsoluteUri),
                (Detail(denied.Detail).GetProperty("workspace").GetString(), Detail(denied.Detail).GetProperty("resource").GetString()));
            Assert.DoesNotContain(events, x => x.SubjectKey == _documents.Url("anonymous") || x.SubjectKey == unavailable);
            Assert.All(events, x => Assert.Equal(_world.SystemActor, x.ActorId));
        }

        // A client resolved but never authorized is retired once unused; the referenced one remains.
        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => { policy.McpClients = McpClientMode.All; policy.SelectedMcpClients = []; });
        var idle = Publish("idle");
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: idle)).Page.StatusCode);
        await SetFetchedAtAsync(idle, DateTimeOffset.UtcNow - TimeSpan.FromDays(31));
        // The gauge is read while the maintenance services, and so the meter, still exist.
        await _world.IssuerServicesAsync(async services =>
        {
            var result = await services.GetRequiredService<Corfedo.Identity.OAuth.Issuer.OAuthMaintenance>().RunAsync(TestContext.Current.CancellationToken);
            listener.RecordObservableInstruments();
            return result;
        }, IssuerConfiguration(), overrides: TrustDocuments, development: true);
        Assert.Equal(1, Total("retired"));
        Assert.Equal(1, measurements.Last(x => x.Name == "corfedo.client_metadata.applications").Value);
    }

    [Fact]
    public async Task The_workspace_policy_refuses_new_authorizations_before_any_fetch_or_row_write()
    {
        var custom = Publish("custom");
        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => { policy.McpClients = McpClientMode.Selected; policy.SelectedMcpClients = ["claude-code", custom]; });
        await RefusedAsync(_browser, "unselected", OAuthWorld.McpUri);
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: custom, resource: OAuthWorld.McpUri.AbsoluteUri)).Page.StatusCode);
        // The selection applies to MCP only.
        Assert.Equal(HttpStatusCode.OK, (await OAuthClient.BeginAsync(_browser, clientId: Publish("api-client"))).Page.StatusCode);

        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => policy.McpAccess = ChannelAccessMode.Off);
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(_browser, clientId: custom, resource: OAuthWorld.McpUri.AbsoluteUri), "mcp off");
        await RefusedAsync(_browser, "mcp-off", OAuthWorld.McpUri);
        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => policy.ApiAccess = ChannelAccessMode.Off);
        await RefusedAsync(_browser, "api-off", OAuthWorld.ApiUri);
    }

    [Theory]
    [InlineData("deselected", "mcp")]
    [InlineData("mcp-off", "mcp")]
    [InlineData("api-off", "api")]
    public async Task A_policy_change_denies_consent_exchange_refresh_and_issued_tokens_on_that_channel_only(string change, string channel)
    {
        // The probe is admitted for the Mcp channel on a path the MCP endpoints do not map.
        var api = await _world.StartApiAsync(combined: true, map: app => app.MapGroup("/mcp").WithMetadata(new Corfedo.Contracts.Execution.ChannelAdmission { Channel = Corfedo.Contracts.Execution.InvocationChannel.Mcp })
            .MapGet("/protected", () => Results.Ok()));
        using var resource = api.Client();
        var clientId = Publish("policy");
        async Task<HttpStatusCode> CallAsync(Uri target, string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target == OAuthWorld.McpUri ? "/mcp/protected" : "/api/v1/connection");
            request.Headers.Authorization = new("Bearer", token);
            using var response = await resource.SendAsync(request, TestContext.Current.CancellationToken);
            return response.StatusCode;
        }
        var grants = new Dictionary<Uri, (TokenResult Tokens, AuthorizationStart PendingStart, string PendingCode, AuthorizationStart Offer)>();
        foreach (var target in new[] { OAuthWorld.ApiUri, OAuthWorld.McpUri })
        {
            var start = await OAuthClient.BeginAsync(_browser, clientId: clientId, resource: target.AbsoluteUri);
            var code = OAuthClient.Code(await OAuthClient.SubmitAsync(_browser, start))!;
            var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
            Assert.True(tokens.Succeeded, tokens.Error);
            Assert.Equal(HttpStatusCode.OK, await CallAsync(target, tokens.AccessToken!));
            var pending = await OAuthClient.BeginAsync(_browser, clientId: clientId, resource: target.AbsoluteUri);
            var pendingCode = OAuthClient.Code(await OAuthClient.SubmitAsync(_browser, pending))!;
            var offer = await OAuthClient.BeginAsync(_browser, clientId: clientId, resource: target.AbsoluteUri);
            Assert.Equal(HttpStatusCode.OK, offer.Page.StatusCode);
            grants[target] = (tokens, pending, pendingCode, offer);
        }

        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy =>
        {
            if (change == "deselected") { policy.McpClients = McpClientMode.Selected; policy.SelectedMcpClients = ["claude-code"]; }
            else if (change == "mcp-off") policy.McpAccess = ChannelAccessMode.Off;
            else policy.ApiAccess = ChannelAccessMode.Off;
        });
        await api.WaitForFeedAsync();
        foreach (var (target, grant) in grants)
        {
            var denied = target == (channel == "mcp" ? OAuthWorld.McpUri : OAuthWorld.ApiUri);
            Assert.Equal(denied ? HttpStatusCode.Forbidden : HttpStatusCode.OK, await CallAsync(target, grant.Tokens.AccessToken!));
            var refreshed = await OAuthClient.RefreshAsync(_client, grant.Tokens.RefreshToken!, clientId: clientId);
            Assert.Equal(denied ? "invalid_grant" : null, refreshed.Error);
            var exchanged = await OAuthClient.ExchangeAsync(_client, grant.PendingCode, grant.PendingStart.Verifier, clientId: clientId);
            Assert.Equal(denied ? "invalid_grant" : null, exchanged.Error);
            using var submitted = await OAuthClient.SubmitAsync(_browser, grant.Offer);
            Assert.Equal(denied ? HttpStatusCode.BadRequest : HttpStatusCode.Redirect, submitted.StatusCode);
            Assert.Equal(denied ? HttpStatusCode.BadRequest : HttpStatusCode.OK,
                (await OAuthClient.BeginAsync(_browser, clientId: clientId, resource: target.AbsoluteUri)).Page.StatusCode);
        }
    }

    [Fact]
    public async Task A_grant_from_one_workspace_is_rejected_on_another_workspace_host()
    {
        var api = await _world.StartApiAsync();
        var clientId = Publish("isolated");
        using var other = _issuer.Client(host: OAuthWorld.OtherIssuerUri.Host);
        var (start, code) = await AuthorizeAsync(clientId);
        Assert.Equal("invalid_grant", (await OAuthClient.ExchangeAsync(other, code, start.Verifier, clientId: clientId)).Error);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: clientId);
        Assert.True(tokens.Succeeded, tokens.Error);
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(other, tokens.RefreshToken!, clientId: clientId)).Error);
        using var resource = api.Client(host: OAuthWorld.OtherIssuerUri.Host);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/connection");
        request.Headers.Authorization = new("Bearer", tokens.AccessToken);
        using var response = await resource.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer error=\"invalid_token\", error_description=\"The issuer associated to the specified token is not valid.\", "
            + "error_uri=\"https://documentation.openiddict.com/errors/ID2088\"", response.Headers.WwwAuthenticate.ToString());
        Assert.True((await OAuthClient.RefreshAsync(_client, tokens.RefreshToken!, clientId: clientId)).Succeeded);
    }

    private async Task RefusedAsync(HttpClient browser, string name, Uri? resource = null)
    {
        var clientId = Publish(name);
        AssertRejectedWithoutRedirect(await OAuthClient.BeginAsync(browser, clientId: clientId, resource: resource?.AbsoluteUri), name);
        Assert.Equal(0, _documents.Requests(name));
        Assert.Equal(0, (await ApplicationAsync(clientId)).Count);
    }

    private static async Task<AuthorizationStart> BeginAsync(HttpClient browser, string url)
    {
        (url, var page) = await OAuthClient.RequestAsync(browser, url);
        return new("", "", url, page, await page.Content.ReadAsStringAsync());
    }

    private async Task ExpireAsync(string clientId)
    {
        await using var db = _world.Identity.SystemDb();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE oauth.applications SET \"Properties\" = jsonb_set(\"Properties\"::jsonb, '{{cimd_expires_at}}', '\"2000-01-01T00:00:00+00:00\"')::text WHERE \"ClientId\" = {clientId}",
            TestContext.Current.CancellationToken);
    }

    private async Task SetFetchedAtAsync(string clientId, DateTimeOffset fetchedAt)
    {
        await using var db = _world.Identity.SystemDb();
        var value = JsonSerializer.Serialize(fetchedAt);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE oauth.applications SET \"Properties\" = jsonb_set(\"Properties\"::jsonb, '{{cimd_fetched_at}}', {value}::jsonb)::text WHERE \"ClientId\" = {clientId}",
            TestContext.Current.CancellationToken);
    }

    private async Task<(int Count, string? Name, string? FetchedAt)> ApplicationAsync(string clientId)
    {
        await using var db = _world.Identity.SystemDb();
        var rows = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().Where(x => x.ClientId == clientId).ToListAsync(TestContext.Current.CancellationToken);
        var properties = rows.Count == 1 && rows[0].Properties is { } json ? JsonDocument.Parse(json).RootElement : default;
        return (rows.Count, rows.FirstOrDefault()?.DisplayName,
            properties.ValueKind == JsonValueKind.Object ? properties.GetProperty(ClientMetadataResolution.FetchedProperty).GetString() : null);
    }

    private static System.Text.Json.JsonElement Detail(string? json) => System.Text.Json.JsonDocument.Parse(json!).RootElement;
}
