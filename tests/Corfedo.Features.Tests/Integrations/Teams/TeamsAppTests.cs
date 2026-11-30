using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Testing.Teams;
using Corvus.Text.Json;
using Corvus.Text.Json.RuntimeEvaluator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Features.Tests.Integrations.Teams.TeamsTestHost;

namespace Corfedo.Features.Tests.Integrations.Teams;

[Trait("Category", "Integration")]
public sealed class TeamsAppTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_tenant_app_is_ready_once_entra_issues_a_token_with_its_credential_and_a_refusal_keeps_it_a_draft_with_the_code()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var bot = teams.RegisterBot(Home);
        teams.AddSecret(bot, "right");
        var app = (await gateway.InvokeAsync(new CreateTeamsAppRequest { Name = "Corfedo" }, Admin(fixture), Ct)).App;
        Assert.Equal((TeamsAppStatus.Draft, TeamsAppKind.Tenant, "https://tenant-a.corfedo.test/webhooks/teams/" + app.Summary.AppId.ToString("N")),
            (app.Summary.Status, app.Summary.Kind, app.MessagingEndpoint));
        Assert.Equal(("https://tenant-a.corfedo.test/integrations/teams/consent/callback", "https://tenant-a.corfedo.test/webhooks/teams/consent/callback",
            "https://tenant-a.corfedo.test/link/callback"), (app.ConsentRedirectUrl, app.ForwardedConsentRedirectUrl, app.LinkRedirectUrl));

        SetTeamsAppCredentialsRequest Credentials(TeamsAppDetail current, string? secret = null, byte[]? certificate = null) => new()
        {
            AppId = current.Summary.AppId, ExpectedRevision = current.Summary.Revision, ApplicationId = Guid.Parse(bot.AppId), HomeTenantId = Guid.Parse(Home),
            ClientSecret = secret, Certificate = certificate
        };
        var refused = (await gateway.InvokeAsync(Credentials(app, secret: "wrong"), Admin(fixture), Ct)).App;
        Assert.Equal((TeamsAppStatus.Draft, TeamsCredentialType.Secret, "AADSTS7000215"), (refused.Summary.Status, refused.Credential, refused.Check?.FailureCode));
        var ready = (await gateway.InvokeAsync(Credentials(refused, secret: "right"), Admin(fixture), Ct)).App;
        Assert.Equal(TeamsAppStatus.Ready, ready.Summary.Status);
        Assert.NotNull(ready.Check?.SucceededAt);
        Assert.Null(ready.Check.FailureCode);

        // A certificate replaces the secret: it is stored as PEM, signs the token request and is checked again.
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Corfedo Teams app", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        teams.AddCertificate(bot, X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert)));
        var replaced = (await gateway.InvokeAsync(Credentials(ready, certificate: certificate.Export(X509ContentType.Pfx, "pass"))
            with { CertificatePassword = "pass" }, Admin(fixture), Ct)).App;
        Assert.Equal((TeamsAppStatus.Ready, TeamsCredentialType.Certificate), (replaced.Summary.Status, replaced.Credential));
        Assert.NotNull(replaced.Check?.SucceededAt);
        Assert.Contains("client_assertion=", teams.CallsTo(TeamsOperations.Token).Last().Body);
        await using (var db = fixture.SystemDb())
            Assert.Equal(1, await db.SecretEnvelopes.IgnoreQueryFilters().CountAsync(x => x.TenantId == fixture.Tenant
                && (x.Purpose == TeamsCredentials.ClientSecretPurpose || x.Purpose == TeamsCredentials.CertificatePurpose), Ct));

        // A wrong certificate password is refused before anything is stored; another tenant's app cannot take the same application ID.
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(Credentials(replaced,
            certificate: certificate.Export(X509ContentType.Pfx, "pass")) with { CertificatePassword = "wrong" }, Admin(fixture), Ct).AsTask())).Code);
        var other = (await gateway.InvokeAsync(new CreateTeamsAppRequest { Name = "Second" }, Admin(fixture), Ct)).App;
        Assert.Equal(FailureCode.AlreadyExists, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(Credentials(other, secret: "right"), Admin(fixture), Ct).AsTask())).Code);

        // An app no integration used is removed with its credential; an app whose setup is not finished too.
        await gateway.InvokeAsync(new RemoveTeamsAppRequest { AppId = replaced.Summary.AppId, ExpectedRevision = replaced.Summary.Revision }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new RemoveTeamsAppRequest { AppId = other.Summary.AppId, ExpectedRevision = other.Summary.Revision }, Admin(fixture), Ct);
        await using (var db = fixture.SystemDb())
        {
            Assert.False(await db.IntegrationApps.IgnoreQueryFilters().AnyAsync(x => x.TenantId == fixture.Tenant, Ct));
            Assert.False(await db.TeamsApps.IgnoreQueryFilters().AnyAsync(x => x.TenantId == fixture.Tenant, Ct));
            Assert.False(await db.SecretEnvelopes.IgnoreQueryFilters().AnyAsync(x => x.TenantId == fixture.Tenant
                && (x.Purpose == TeamsCredentials.ClientSecretPurpose || x.Purpose == TeamsCredentials.CertificatePurpose), Ct));
        }
    }

    [Fact]
    public async Task The_package_holds_the_manifest_of_the_bot_as_a_custom_engine_agent_and_both_icons()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (appId, bot) = await TenantAppAsync(gateway, fixture, teams);

        var package = await gateway.InvokeAsync(new IssueTeamsAppPackageRequest { AppId = appId }, Admin(fixture), Ct);

        Assert.Equal("corfedo-teams-1.0.0.zip", package.FileName);
        using var zip = new ZipArchive(new MemoryStream(package.Package));
        Assert.Equal(["color.png", "manifest.json", "outline.png"], zip.Entries.Select(x => x.FullName).Order());
        var manifest = JsonNode.Parse(zip.GetEntry("manifest.json")!.Open())!.AsObject();
        Assert.Equal(("1.30", bot.AppId, "Corfedo", "Corfedo"), ((string?)manifest["manifestVersion"], (string?)manifest["id"], (string?)manifest["name"]!["short"],
            (string?)manifest["developer"]!["name"]));
        Assert.Equal("1.0.0", (string?)manifest["version"]);
        // The app asks for no resource-specific permissions.
        Assert.Null(manifest["authorization"]);
        // Teams publishes an app with the team scope only when it declares support for shared and private channels.
        Assert.Equal("tier1", (string?)manifest["supportsChannelFeatures"]);
        var botEntry = manifest["bots"]!.AsArray().Single()!;
        Assert.Equal(bot.AppId, (string?)botEntry["botId"]);
        Assert.Equal(["personal", "team", "groupChat", "copilot"], botEntry["scopes"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(TeamsPackage.PromptStarters.Count, botEntry["commandLists"]![0]!["commands"]!.AsArray().Count);
        Assert.Equal(bot.AppId, (string?)manifest["webApplicationInfo"]!["id"]);
        var agent = manifest["copilotAgents"]!["customEngineAgents"]!.AsArray().Single()!;
        Assert.Equal(("bot", bot.AppId), ((string?)agent["type"], (string?)agent["id"]));
        Assert.Equal(["tenant-a.corfedo.test"], manifest["validDomains"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(("https://tenant-a.corfedo.test/", "https://tenant-a.corfedo.test/privacy", "https://tenant-a.corfedo.test/terms"),
            ((string?)manifest["developer"]!["websiteUrl"], (string?)manifest["developer"]!["privacyUrl"], (string?)manifest["developer"]!["termsOfUseUrl"]));
        // Teams requires a 192-pixel colour icon and a 32-pixel outline icon.
        Assert.Equal((192, 192), PngSize(zip.GetEntry("color.png")!));
        Assert.Equal((32, 32), PngSize(zip.GetEntry("outline.png")!));
        Assert.True((string?)manifest["description"]!["short"] is { Length: <= 80 });
        Assert.Empty(ManifestSchemaErrors(manifest.ToJsonString()));
        var unknown = manifest.DeepClone().AsObject();
        unknown["unknownProperty"] = true;
        Assert.NotEmpty(ManifestSchemaErrors(unknown.ToJsonString()));
    }

    [Fact]
    public async Task The_package_version_is_raised_only_when_the_package_content_changes()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (appId, _) = await TenantAppAsync(gateway, fixture, teams);
        async Task<string?> VersionAsync()
        {
            var package = await gateway.InvokeAsync(new IssueTeamsAppPackageRequest { AppId = appId }, Admin(fixture), Ct);
            using var zip = new ZipArchive(new MemoryStream(package.Package));
            return (string?)JsonNode.Parse(zip.GetEntry("manifest.json")!.Open())!["version"];
        }

        // Downloading the same content again keeps its version, so the package Teams has installed stays current.
        Assert.Equal("1.0.0", await VersionAsync());
        Assert.Equal("1.0.0", await VersionAsync());
        // Content written by another Corfedo, such as another workspace address or manifest, gets the next version.
        await using (var db = fixture.SystemDb())
            await db.TeamsApps.IgnoreQueryFilters().Where(x => x.AppId == appId)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.PackageFingerprint, new byte[32]), Ct);
        Assert.Equal("2.0.0", await VersionAsync());
        Assert.Equal("2.0.0", await VersionAsync());
    }

    // Microsoft's published manifest schema of the package's version (MIT, github.com/OfficeDev/microsoft-teams-app-schema), a JSON Schema
    // draft-04 document without external references.
    private static List<string> ManifestSchemaErrors(string manifest)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Integrations", "Teams", "Schema", "MicrosoftTeams.schema.json");
        using var evaluator = JsonSchemaEvaluator.Compile(File.ReadAllText(path), new JsonSchemaEvaluatorOptions { DefaultDialect = JsonSchemaDialect.Draft4 });
        using var results = JsonSchemaResultsCollector.CreateUnrented(JsonSchemaResultsLevel.Detailed, 16);
        if (evaluator.Evaluate(manifest, results)) return [];
        return [.. results.EnumerateResults().Where(x => !x.IsMatch).Select(x => $"{x.GetDocumentEvaluationLocationText()}: {x.GetMessageText()}")];
    }

    [Fact]
    public async Task A_configured_deployment_app_is_ready_for_every_tenant_and_its_credentials_stay_in_configuration()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var bot = teams.RegisterBot(Home);
        teams.AddSecret(bot, "configured");
        using var host = await StartAsync(fixture, teams, directory =>
        {
            var secret = Path.Combine(directory, "teams.secret");
            File.WriteAllText(secret, "configured\n");
            return new()
            {
                ["Integrations:Teams:Apps:0:ApplicationId"] = bot.AppId, ["Integrations:Teams:Apps:0:TenantId"] = Home, ["Integrations:Teams:Apps:0:Name"] = "Corfedo",
                ["Integrations:Teams:Apps:0:ClientSecretFile"] = secret
            };
        });
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var appId = TeamsDeploymentApp.IdOf(Guid.Parse(bot.AppId));
        await using (var db = fixture.SystemDb())
            for (var deadline = DateTime.UtcNow.AddSeconds(10); !await db.TeamsApps.IgnoreQueryFilters().AnyAsync(x => x.AppId == appId, Ct); await Task.Delay(50, Ct))
                Assert.True(DateTime.UtcNow < deadline, "The deployment app's row was not written.");

        var app = (await gateway.InvokeAsync(new GetTeamsAppRequest { AppId = appId }, Admin(fixture), Ct)).App;
        Assert.Equal((TeamsAppKind.Deployment, TeamsAppStatus.Ready, (TeamsCredentialType?)null, Guid.Parse(Home)),
            (app.Summary.Kind, app.Summary.Status, app.Credential, app.HomeTenantId));
        // A deployment app serves every tenant on the deployment's address, and configuration alone changes it: a tenant does not find it to change.
        var hosting = host.Services.GetRequiredService<HostingOptions>();
        Assert.Equal(TeamsAddresses.Messaging(hosting.FinderOrigin ?? hosting.PublicOrigin!, appId).AbsoluteUri, app.MessagingEndpoint);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new SetTeamsAppEnabledRequest
        {
            AppId = appId, ExpectedRevision = app.Summary.Revision, Enabled = false
        }, Admin(fixture), Ct).AsTask())).Code);
        await using (var db = fixture.SystemDb())
            Assert.Equal(TeamsAppAudience.MultipleOrganizations, (await db.TeamsApps.IgnoreQueryFilters().SingleAsync(x => x.AppId == appId, Ct)).Audience);
        // Configuration issues the deployment app's package version, which every tenant downloads alike.
        var package = await gateway.InvokeAsync(new IssueTeamsAppPackageRequest { AppId = appId }, Admin(fixture), Ct);
        Assert.Equal("corfedo-teams-1.0.0.zip", package.FileName);
        // A process whose configuration differs from the one that issued the version does not serve its own content under that version.
        await using (var db = fixture.SystemDb())
            await db.TeamsApps.IgnoreQueryFilters().Where(x => x.AppId == appId).ExecuteUpdateAsync(x => x.SetProperty(t => t.PackageFingerprint, new byte[32]), Ct);
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new IssueTeamsAppPackageRequest { AppId = appId }, Admin(fixture), Ct).AsTask())).Code);
    }

    private static (int Width, int Height) PngSize(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        var header = new byte[24];
        stream.ReadExactly(header);
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20)));
    }
}
