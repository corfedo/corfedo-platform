using Corfedo.Contracts.Access;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Web.Tests.WebApi;

/// <summary>The setup Web API without a browser session: the secret exchange, the setup cookie and the hand-off to the workspace's host.</summary>
[Trait("Category", "Integration")]
public sealed class SetupWebApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Finder = "app";
    private const string Secret = "setup-secret-of-at-least-32-characters";

    [Fact]
    public async Task The_secret_starts_setup_on_the_finder_host_and_a_single_use_hand_off_continues_it_on_the_workspace_host()
    {
        var secretFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(secretFile, Secret + "\n", Ct);
            await using var f = await BrowserFixture.CreateAsync(remote: false, setupSecretFile: secretFile);
            var finder = await StatusAsync(f, Finder);
            Assert.Equal((false, true, null), (finder.Completed, finder.Base, finder.Session));
            Assert.Equal("corfedo.test", finder.AddressSuffix?.TrimStart('.'));
            Assert.False((await StatusAsync(f, BrowserFixture.InstallationSlug)).Base);

            using (var forged = await f.Post("/web-api/setup/secret", new BrowserSetupSecret { Secret = Secret }, slug: Finder))
                Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            using (var wrong = await f.Post("/web-api/setup/secret", new BrowserSetupSecret { Secret = "wrong" }, finder.AntiforgeryToken, slug: Finder))
                Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
            // Setup starts only on the base host.
            var workspaceToken = (await StatusAsync(f, BrowserFixture.InstallationSlug)).AntiforgeryToken;
            using (var elsewhere = await f.Post("/web-api/setup/secret", new BrowserSetupSecret { Secret = Secret }, workspaceToken, slug: BrowserFixture.InstallationSlug))
                Assert.Equal(HttpStatusCode.NotFound, elsewhere.StatusCode);
            using (var started = await f.Post("/web-api/setup/secret", new BrowserSetupSecret { Secret = Secret }, finder.AntiforgeryToken, slug: Finder))
            {
                Assert.Equal(HttpStatusCode.NoContent, started.StatusCode);
                var cookie = Assert.Single(started.Headers.GetValues("Set-Cookie"), x => x.StartsWith("__Host-corfedo-setup=", StringComparison.Ordinal));
                Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
            }
            var session = (await StatusAsync(f, Finder)).Session!;
            Assert.Equal((BrowserSetupPurpose.Setup, f.Tenant, false), (session.Purpose, session.Workspace!.TenantId, session.OnWorkspaceHost));
            // The host-only cookie does not reach the workspace host.
            Assert.Null((await StatusAsync(f, BrowserFixture.InstallationSlug)).Session);

            using var handOff = await f.Post("/web-api/setup/hand-off", new { }, finder.AntiforgeryToken, slug: Finder);
            var url = new Uri((await handOff.Content.ReadFromJsonAsync<BrowserSetupHandOffCreated>(Json, Ct))!.Url);
            Assert.Equal(("team.corfedo.test", "/setup"), (url.Host, url.AbsolutePath));
            var code = url.Fragment["#handoff=".Length..];
            using (var replay = await f.Post("/web-api/setup/hand-off/consume", new BrowserSetupHandOff { Code = code + "x" }, workspaceToken, slug: BrowserFixture.InstallationSlug))
                Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
            using (var consumed = await f.Post("/web-api/setup/hand-off/consume", new BrowserSetupHandOff { Code = code }, workspaceToken, slug: BrowserFixture.InstallationSlug))
                Assert.Equal(HttpStatusCode.NoContent, consumed.StatusCode);
            var moved = (await StatusAsync(f, BrowserFixture.InstallationSlug)).Session!;
            Assert.Equal((true, session.ExpiresAt), (moved.OnWorkspaceHost, moved.ExpiresAt));
            // The code works once, and the token it replaced no longer authenticates on the finder host.
            using (var again = await f.Post("/web-api/setup/hand-off/consume", new BrowserSetupHandOff { Code = code }, workspaceToken, slug: BrowserFixture.InstallationSlug))
                Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
            Assert.Null((await StatusAsync(f, Finder)).Session);

            await using (var db = f.Web.SystemDb())
            {
                (await db.Installations.IgnoreQueryFilters().SingleAsync(Ct)).SetupCompletedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(Ct);
            }
            var completed = await StatusAsync(f, Finder);
            Assert.Equal((true, null), (completed.Completed, completed.Session));
            using (var reused = await f.Post("/web-api/setup/secret", new BrowserSetupSecret { Secret = Secret }, completed.AntiforgeryToken, slug: Finder))
                Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
            // Each exchange allows five attempts a minute per client address, on any host.
            using (var limited = await f.Post("/web-api/setup/secret", new BrowserSetupSecret { Secret = Secret }, completed.AntiforgeryToken, slug: Finder))
                Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            // Another spelling of the path reaches the same endpoint and its limit.
            using (var respelled = await f.Post("/web-api/setup/Secret/", new BrowserSetupSecret { Secret = Secret }, completed.AntiforgeryToken, slug: Finder))
                Assert.Equal(HttpStatusCode.TooManyRequests, respelled.StatusCode);
        }
        finally { File.Delete(secretFile); }
    }

    [Fact]
    public async Task A_setup_secret_shorter_than_32_characters_disables_setup()
    {
        var secretFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(secretFile, "short-setup-secret\n", Ct);
            await using var f = await BrowserFixture.CreateAsync(remote: false, setupSecretFile: secretFile);
            var finder = await StatusAsync(f, Finder);
            using var refused = await f.Post("/web-api/setup/secret", new BrowserSetupSecret { Secret = "short-setup-secret" }, finder.AntiforgeryToken, slug: Finder);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Null((await StatusAsync(f, Finder)).Session);
        }
        finally { File.Delete(secretFile); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_bundled_template_takes_its_issuer_client_and_secret_from_the_operator_configuration(bool configured)
    {
        var secretFile = Path.GetTempFileName();
        var clientSecretFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(secretFile, Secret + "\n", Ct);
            await File.WriteAllTextAsync(clientSecretFile, "bundled-client-secret\n", Ct);
            var bundled = configured ? new BundledAccountService { Issuer = new("https://auth.team.corfedo.test/realms/corfedo"), ClientId = "corfedo-web", ClientSecretFile = clientSecretFile } : null;
            await using var f = await BrowserFixture.CreateAsync(remote: false, setupSecretFile: secretFile, bundled: bundled);
            var finder = await StatusAsync(f, Finder);
            using (var started = await f.Post("/web-api/setup/secret", new BrowserSetupSecret { Secret = Secret }, finder.AntiforgeryToken, slug: Finder))
                Assert.Equal(HttpStatusCode.NoContent, started.StatusCode);
            using var handOff = await f.Post("/web-api/setup/hand-off", new { }, finder.AntiforgeryToken, slug: Finder);
            var code = new Uri((await handOff.Content.ReadFromJsonAsync<BrowserSetupHandOffCreated>(Json, Ct))!.Url).Fragment["#handoff=".Length..];
            var token = (await StatusAsync(f, BrowserFixture.InstallationSlug)).AntiforgeryToken;
            using (var consumed = await f.Post("/web-api/setup/hand-off/consume", new BrowserSetupHandOff { Code = code }, token, slug: BrowserFixture.InstallationSlug))
                Assert.Equal(HttpStatusCode.NoContent, consumed.StatusCode);
            var session = (await StatusAsync(f, BrowserFixture.InstallationSlug)).Session!;
            Assert.Equal(configured ? ("https://auth.team.corfedo.test/realms/corfedo", "corfedo-web") : null,
                session.BundledProvider is { } provider ? (provider.Issuer, provider.ClientId) : ((string, string)?)null);

            // Whatever the browser sends for the bundled template, the connection uses the configured issuer, client and secret.
            var configuration = new BrowserSignInConfiguration { Issuer = "https://elsewhere.test", ClientId = "other", Scopes = ["openid", "profile", "email"],
                Template = BrowserSignInTemplate.Bundled, SubjectMapping = BrowserSubjectMapping.Subject, EmailClaim = "email", DisplayNameClaim = "name" };
            using var created = await f.Post("/web-api/setup/connections", new BrowserSignInConnectionCreate { Name = "Accounts", Configuration = configuration, ClientSecret = "" },
                token, slug: BrowserFixture.InstallationSlug);
            if (!configured)
            {
                Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
                return;
            }
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var connection = Assert.Single((await StatusAsync(f, BrowserFixture.InstallationSlug)).Session!.Connections, x => x.Connection.Name == "Accounts");
            var stored = (connection.Candidate ?? connection.Working)!.Configuration;
            Assert.Equal(("https://auth.team.corfedo.test/realms/corfedo", "corfedo-web", BrowserSignInTemplate.Bundled), (stored.Issuer, stored.ClientId, stored.Template));
            await using var db = f.Web.SystemDb();
            Assert.True(await db.SignInConnectionRevisions.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).AnyAsync(x => x.ConnectionId == connection.Connection.ConnectionId && (x.SecretId != null || x.InstallationSecretId != null), Ct));
        }
        finally { File.Delete(secretFile); File.Delete(clientSecretFile); }
    }

    private static async Task<BrowserSetupStatus> StatusAsync(BrowserFixture f, string host)
    {
        using var response = await f.Get("/web-api/setup", host);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<BrowserSetupStatus>(Json, Ct))!;
    }
}
