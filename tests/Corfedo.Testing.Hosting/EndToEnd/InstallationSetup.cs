using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Corfedo.Testing.Hosting.EndToEnd;

/// <summary>An identity provider user that signs in through Keycloak's login form.</summary>
public sealed record SetupUser(string Username, string Password);

/// <summary>A Keycloak client a setup connection signs in through.</summary>
public sealed record SetupProvider(string Issuer, string ClientId, string ClientSecret, string Name = "Test OIDC");

/// <summary>
/// Drives installation setup over the Web API like the <c>/setup</c> page: the setup secret, the workspace, the hand-off to the workspace
/// host of a multi-tenant installation, the connection, the test sign-in through Keycloak's login form and the confirmation, through
/// <see cref="LoopbackHttp"/>.
/// </summary>
public sealed partial class InstallationSetup : IDisposable
{
    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _client;
    private readonly Dictionary<string, string> _tokens = [];

    public InstallationSetup()
    {
        _client = new(LoopbackHttp.Handler(_cookies)) { Timeout = TimeSpan.FromSeconds(60) };
    }

    /// <summary>
    /// Sets up the installation: on <paramref name="baseOrigin"/> (the finder host, or the single-tenant host) with the secret, then on the
    /// workspace's host. Returns the workspace and its connection.
    /// </summary>
    public async Task<(Guid TenantId, Guid ConnectionId)> RunAsync(Uri baseOrigin, string secret, string name, string slug, SetupProvider provider,
        SetupUser administrator, CancellationToken cancellationToken = default)
    {
        await StartAsync(baseOrigin, secret, cancellationToken);
        var workspace = await CreateWorkspaceAsync(baseOrigin, name, slug, cancellationToken);
        var origin = new Uri(workspace.GetProperty("origin").GetString()!);
        await WaitForWorkspaceAsync(origin, cancellationToken);
        if (origin.Authority != baseOrigin.Authority) await HandOffAsync(baseOrigin, origin, cancellationToken);
        var connection = await CreateConnectionAsync(origin, provider, cancellationToken);
        await TestAsync(origin, connection, administrator, cancellationToken);
        await PostAsync(origin, "/web-api/setup/complete", new { connectionId = connection }, cancellationToken);
        return (workspace.GetProperty("tenantId").GetGuid(), connection);
    }

    public async Task StartAsync(Uri origin, string secret, CancellationToken cancellationToken = default) =>
        await PostAsync(origin, "/web-api/setup/secret", new { secret }, cancellationToken);

    public async Task<JsonElement> CreateWorkspaceAsync(Uri origin, string name, string slug, CancellationToken cancellationToken = default) =>
        await PostAsync(origin, "/web-api/setup/workspace", new { name, slug }, cancellationToken);

    /// <summary>
    /// Waits until the web replicas behind <paramref name="origin"/> serve the new workspace there: replicas learn a workspace's host from the
    /// change feed, and until then answer its Web API with 404. Several answers in a row cover replicas behind a round-robin front.
    /// </summary>
    public async Task WaitForWorkspaceAsync(Uri origin, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        for (var served = 0; served < 4;)
        {
            using (var response = await _client.GetAsync(new Uri(origin, "/web-api/session"), cancellationToken))
                served = response.StatusCode == HttpStatusCode.NotFound ? 0 : served + 1;
            if (served > 0) continue;
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException($"{origin} does not serve the new workspace.");
            await Task.Delay(200, cancellationToken);
        }
    }

    /// <summary>Moves the setup session from the finder host to the workspace's host with a single-use code.</summary>
    public async Task HandOffAsync(Uri finder, Uri workspace, CancellationToken cancellationToken = default)
    {
        var url = new Uri((await PostAsync(finder, "/web-api/setup/hand-off", new { }, cancellationToken)).GetProperty("url").GetString()!);
        if (url.Authority != workspace.Authority || !url.Fragment.StartsWith("#handoff=", StringComparison.Ordinal))
            throw new InvalidOperationException("The hand-off does not continue on the workspace's host.");
        await PostAsync(workspace, "/web-api/setup/hand-off/consume", new { code = url.Fragment["#handoff=".Length..] }, cancellationToken);
    }

    public async Task<Guid> CreateConnectionAsync(Uri origin, SetupProvider provider, CancellationToken cancellationToken = default) =>
        (await PostAsync(origin, "/web-api/setup/connections", new
        {
            name = provider.Name, clientSecret = provider.ClientSecret,
            configuration = new { issuer = provider.Issuer, clientId = provider.ClientId, scopes = new[] { "openid", "profile", "email" }, template = "Generic",
                subjectMapping = "Subject", emailClaim = "email", displayNameClaim = "name", conditions = Array.Empty<object>() }
        }, cancellationToken)).GetProperty("connectionId").GetGuid();

    /// <summary>Runs the setup session's test sign-in through the connection's candidate with Keycloak's login form.</summary>
    public async Task TestAsync(Uri origin, Guid connection, SetupUser user, CancellationToken cancellationToken = default)
    {
        using var start = await _client.GetAsync(new Uri(origin, $"/web-api/setup/connections/{connection}/test"), cancellationToken);
        if (start.StatusCode != HttpStatusCode.Redirect || start.Headers.Location is not { } authorize)
            throw new InvalidOperationException($"The test sign-in did not start ({(int)start.StatusCode}).");
        // The provider may redirect within itself before it shows the form.
        var form = await _client.GetAsync(authorize, cancellationToken);
        for (var redirects = 0; form.StatusCode == HttpStatusCode.Redirect && form.Headers.Location is { } next && redirects < 5; redirects++)
        {
            var location = new Uri(authorize, next);
            if (location.Authority != authorize.Authority) break;
            form.Dispose();
            form = await _client.GetAsync(location, cancellationToken);
        }
        string login;
        using (form)
        {
            if (form.StatusCode != HttpStatusCode.OK)
                throw new InvalidOperationException($"The provider's sign-in did not load ({(int)form.StatusCode} {form.Headers.Location}).");
            login = await form.Content.ReadAsStringAsync(cancellationToken);
        }
        var action = LoginForm().Match(login);
        if (!action.Success) throw new InvalidOperationException("The Keycloak sign-in form did not load.");
        using var signedIn = await _client.PostAsync(WebUtility.HtmlDecode(action.Groups[1].Value),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = user.Username, ["password"] = user.Password }), cancellationToken);
        // The platform requests the form_post response mode: Keycloak answers with a self-submitting form to the callback.
        var page = await signedIn.Content.ReadAsStringAsync(cancellationToken);
        var callback = CallbackForm().Match(page);
        if (!signedIn.IsSuccessStatusCode || !callback.Success) throw new InvalidOperationException($"Keycloak sign-in as {user.Username} failed.");
        var fields = HiddenInput().Matches(page).ToDictionary(x => WebUtility.HtmlDecode(x.Groups[1].Value), x => WebUtility.HtmlDecode(x.Groups[2].Value));
        using var recorded = await _client.PostAsync(WebUtility.HtmlDecode(callback.Groups[1].Value), new FormUrlEncodedContent(fields), cancellationToken);
        if (recorded.StatusCode != HttpStatusCode.Redirect || recorded.Headers.Location?.OriginalString != "/setup")
            throw new InvalidOperationException($"The test sign-in was not recorded ({(int)recorded.StatusCode}).");
    }

    public async Task<JsonElement> PostAsync(Uri origin, string path, object body, CancellationToken cancellationToken = default)
    {
        if (!_tokens.TryGetValue(origin.Authority, out var token))
            _tokens[origin.Authority] = token = (await GetAsync(origin, "/web-api/setup", cancellationToken)).GetProperty("antiforgeryToken").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, path)) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Corfedo-CSRF", token);
        using var response = await _client.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"POST {path} returned {(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<JsonElement> GetAsync(Uri origin, string path, CancellationToken cancellationToken = default)
    {
        using var response = await _client.GetAsync(new Uri(origin, path), cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"GET {path} returned {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public void Dispose() => _client.Dispose();

    [GeneratedRegex("<form[^>]*id=\"kc-form-login\"[^>]*action=\"([^\"]+)\"")]
    private static partial Regex LoginForm();
    [GeneratedRegex("<form[^>]*action=\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex CallbackForm();
    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenInput();
}
