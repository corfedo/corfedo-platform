using System.Text.Json;
using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.Composition;
using Corfedo.Identity.OAuth;
using Corfedo.Identity.OAuth.ClientMetadata;
using Corfedo.Identity.OAuth.Keys;
using Corfedo.Runtime.Configuration;
using Corfedo.Testing.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Host.Roles;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.Tests.OAuth.Keys;

[Trait("Category", "Unit")]
public sealed class OAuthKeyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "corfedo-keys-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private IConfiguration Configuration(string? issuerFile = null, string? verificationFile = null) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Identity:OAuth:KeySetFile"] = issuerFile, ["Identity:OAuth:VerificationKeySetFile"] = verificationFile
    }).Build();

    private string File(string json, string name = "keys.json") => OAuthKeyFiles.Write(_directory, name, json);

    [Fact]
    public void The_issuer_loads_private_signing_and_encryption_keys_in_file_order_and_derives_public_verification_keys()
    {
        var path = File(OAuthKeyFiles.Set(OAuthKeyFiles.Signing("sig-2"), OAuthKeyFiles.SigningEc("sig-1"), OAuthKeyFiles.Encryption("enc-1"), OAuthKeyFiles.Symmetric("enc-2", 32)));
        var options = OAuthKeys.LoadIssuer(Configuration(path));
        Assert.Equal(["sig-2", "sig-1"], options.SigningKeys.Select(x => x.KeyId));
        Assert.Equal(["enc-1", "enc-2"], options.EncryptionKeys.Select(x => x.KeyId));
        Assert.Equal(["sig-2", "sig-1"], options.VerificationKeys.Select(x => x.KeyId));
        foreach (var key in options.VerificationKeys)
        {
            if (key is RsaSecurityKey rsa) Assert.Null(rsa.Parameters.D);
            else Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => ((ECDsaSecurityKey)key).ECDsa.ExportParameters(true));
        }
    }

    [Fact]
    public void Public_sets_contain_only_public_signing_members_and_validation_roles_accept_them()
    {
        var privateSet = OAuthKeyFiles.Set(OAuthKeyFiles.Signing("sig-1"), OAuthKeyFiles.SigningEc("sig-2"), OAuthKeyFiles.Encryption("enc-1"));
        var publicSet = OAuthKeys.PublicSet(privateSet);
        using var document = JsonDocument.Parse(publicSet);
        var keys = document.RootElement.GetProperty("keys").EnumerateArray().ToArray();
        Assert.Equal(["sig-1", "sig-2"], keys.Select(x => x.GetProperty("kid").GetString()));
        foreach (var key in keys)
            foreach (var secret in new[] { "d", "p", "q", "dp", "dq", "qi", "k" }) Assert.False(key.TryGetProperty(secret, out _), secret);
        var options = OAuthKeys.LoadValidation(Configuration(verificationFile: File(publicSet, "public.json")));
        Assert.Equal(["sig-1", "sig-2"], options.VerificationKeys.Select(x => x.KeyId));
        Assert.Empty(options.SigningKeys);
        Assert.Empty(options.EncryptionKeys);
    }

    [Fact]
    public void A_new_issuer_set_holds_a_P256_signing_key_and_a_256_bit_encryption_key_that_the_issuer_loads()
    {
        var set = OAuthKeys.NewIssuerSet();
        using var document = JsonDocument.Parse(set);
        var keys = document.RootElement.GetProperty("keys").EnumerateArray().ToArray();
        string Members(JsonElement key) => string.Join(' ', key.EnumerateObject().Select(x => x.Name));
        string Member(JsonElement key, string name) => key.GetProperty(name).GetString()!;
        Assert.Equal(["kty crv use alg kid x y d", "kty use kid k"], keys.Select(Members));
        Assert.Equal(["EC", "P-256", "sig", "ES256", "signing-1"], new[] { "kty", "crv", "use", "alg", "kid" }.Select(x => Member(keys[0], x)));
        Assert.Equal(["oct", "enc", "encryption-1"], new[] { "kty", "use", "kid" }.Select(x => Member(keys[1], x)));
        foreach (var (key, name) in new[] { (keys[0], "x"), (keys[0], "y"), (keys[0], "d"), (keys[1], "k") })
            Assert.Equal(32, Base64UrlEncoder.DecodeBytes(Member(key, name)).Length);

        var options = OAuthKeys.LoadIssuer(Configuration(File(set)));
        var signing = Assert.IsType<ECDsaSecurityKey>(Assert.Single(options.SigningKeys));
        var verification = Assert.IsType<ECDsaSecurityKey>(Assert.Single(options.VerificationKeys));
        Assert.IsType<SymmetricSecurityKey>(Assert.Single(options.EncryptionKeys));
        byte[] data = [1, 2, 3];
        var signature = signing.ECDsa.SignData(data, System.Security.Cryptography.HashAlgorithmName.SHA256);
        Assert.True(verification.ECDsa.VerifyData(data, signature, System.Security.Cryptography.HashAlgorithmName.SHA256));

        using var other = JsonDocument.Parse(OAuthKeys.NewIssuerSet());
        var otherKeys = other.RootElement.GetProperty("keys").EnumerateArray().ToArray();
        Assert.NotEqual(Member(keys[0], "d"), Member(otherKeys[0], "d"));
        Assert.NotEqual(Member(keys[1], "k"), Member(otherKeys[1], "k"));
    }

    [Fact]
    public void Validation_roles_reject_private_or_non_signing_material_and_need_no_issuer_file()
    {
        var withPrivate = File(OAuthKeyFiles.Set(OAuthKeyFiles.Signing("sig-1")), "private.json");
        Assert.Throws<InvalidOperationException>(() => OAuthKeys.LoadValidation(Configuration(verificationFile: withPrivate)));
        var encryption = File(OAuthKeyFiles.Set(OAuthKeyFiles.Signing("sig-1", includePrivate: false), OAuthKeyFiles.Encryption("enc-1")), "mixed.json");
        Assert.Throws<InvalidOperationException>(() => OAuthKeys.LoadValidation(Configuration(verificationFile: encryption)));
        Assert.Throws<InvalidOperationException>(() => OAuthKeys.LoadValidation(Configuration(issuerFile: withPrivate)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty-set")]
    [InlineData("not-json")]
    [InlineData("public-only-signing")]
    [InlineData("no-encryption-key")]
    [InlineData("duplicate-kid")]
    [InlineData("missing-kid")]
    [InlineData("weak-rsa")]
    [InlineData("short-symmetric")]
    [InlineData("unsupported-algorithm")]
    [InlineData("unknown-use")]
    public void Missing_or_unsuitable_issuer_key_material_stops_startup(string defect)
    {
        var signing = OAuthKeyFiles.Signing("sig-1");
        var encryption = OAuthKeyFiles.Encryption("enc-1");
        var path = defect switch
        {
            "missing" => Path.Combine(_directory, "absent.json"),
            "empty-set" => File("{\"keys\":[]}"),
            "not-json" => File("not json"),
            "public-only-signing" => File(OAuthKeyFiles.Set(OAuthKeyFiles.Signing("sig-1", includePrivate: false), encryption)),
            "no-encryption-key" => File(OAuthKeyFiles.Set(signing)),
            "duplicate-kid" => File(OAuthKeyFiles.Set(signing, OAuthKeyFiles.Signing("sig-1"), encryption)),
            "missing-kid" => File(OAuthKeyFiles.Set(OAuthKeyFiles.Signing(""), encryption)),
            "weak-rsa" => File(OAuthKeyFiles.Set(OAuthKeyFiles.Signing("weak", 1024), encryption)),
            "short-symmetric" => File(OAuthKeyFiles.Set(signing, OAuthKeyFiles.Symmetric("enc-1", 16))),
            "unsupported-algorithm" => File(OAuthKeyFiles.Set(OAuthKeyFiles.Signing("sig-1", alg: "HS256"), encryption)),
            _ => File(OAuthKeyFiles.Set(signing, new Dictionary<string, object?>(encryption) { ["use"] = "other" }))
        };
        Assert.Throws<InvalidOperationException>(() => OAuthKeys.LoadIssuer(Configuration(path)));
        Assert.False(Directory.Exists(_directory) && Directory.GetFiles(_directory).Any(x => Path.GetFileName(x) != Path.GetFileName(path)), "No replacement key is generated.");
    }

    [Theory]
    [InlineData("Identity:OAuth:AccessTokenLifetime", "08:00:00")]
    [InlineData("Identity:OAuth:AccessTokenLifetime", "00:09:59")]
    public void Inconsistent_lifetimes_stop_startup(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        Assert.Throws<InvalidOperationException>(() => Settings.Bind<OAuthSettings>(configuration));
    }
    [Fact]
    public void Private_network_client_metadata_is_accepted_only_by_development_hosts()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:OAuth:ClientMetadata:Enabled"] = "true", ["Identity:OAuth:ClientMetadata:AllowPrivateNetwork"] = "true", ["Identity:OAuth:ClientMetadata:FetchTimeout"] = "00:00:03"
        }).Build();
        Assert.Throws<OptionsValidationException>(() => Issuer(configuration, development: false).ClientMetadata);
        var options = Issuer(configuration, development: true).ClientMetadata;
        Assert.True(options.Enabled);
        Assert.True(options.AllowPrivateNetwork);
        Assert.Equal(TimeSpan.FromSeconds(3), options.FetchTimeout);
    }

    [Fact]
    public void Host_configuration_loads_nested_limits_timeouts_and_maintenance_policy()
    {
        var configuration = new ConfigurationBuilder().AddConfiguration(Configuration()).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:OAuth:Human:MaxAuthenticationAge"] = "12:00:00", ["Identity:OAuth:Human:ConnectionLifetime"] = "15.00:00:00",
            ["Identity:OAuth:Human:InactivityExpiry"] = "2.00:00:00", ["Identity:OAuth:Human:MinimumAuthenticationAge"] = "00:10:00",
            ["Identity:OAuth:Human:MaximumAuthenticationAge"] = "3.00:00:00", ["Identity:OAuth:Human:MinimumLifetime"] = "02:00:00",
            ["Identity:OAuth:Human:MaximumLifetime"] = "60.00:00:00", ["Identity:OAuth:Human:MaximumInactivity"] = "10.00:00:00",
            ["Identity:OAuth:Assertions:MaximumJtiLength"] = "64", ["Identity:OAuth:Assertions:MaximumLifetime"] = "00:00:45",
            ["Identity:OAuth:Assertions:MaximumFutureIssue"] = "00:00:05", ["Identity:OAuth:Assertions:MaximumPastIssue"] = "00:01:00",
            ["Identity:ApiKeys:PersonalKeysEnabledByDefault"] = "false", ["Identity:ApiKeys:PersonalDefaultLifetime"] = "30.00:00:00",
            ["Identity:ApiKeys:PersonalMaximumLifetime"] = "180.00:00:00", ["Identity:ApiKeys:MaximumActiveKeysPerActor"] = "12",
            ["Identity:OAuth:Dpop:ProofMaximumAge"] = "00:00:30", ["Identity:OAuth:Dpop:ProofMaximumFutureSkew"] = "00:00:02",
            ["Identity:OAuth:Dpop:ResourceReplayCacheEntries"] = "1000",
            ["Identity:OAuth:Maintenance:Interval"] = "00:01:00", ["Identity:OAuth:Maintenance:BatchSize"] = "20",
            ["Identity:OAuth:Maintenance:MaximumBatchesPerRun"] = "3", ["Identity:OAuth:Maintenance:RunBudget"] = "00:00:10",
            ["Identity:OAuth:Maintenance:RetentionMargin"] = "2.00:00:00", ["Identity:OAuth:Maintenance:LongestIssuedRefreshLifetime"] = "60.00:00:00",
            ["Identity:OAuth:LockTimeout"] = "00:00:03", ["Identity:OAuth:CommitTimeout"] = "00:00:07",
            ["Identity:OAuth:AccessTokenLifetime"] = "00:30:00", ["Identity:OAuth:AuthorizationCodeLifetime"] = "00:02:00",
            ["Identity:OAuth:InteractionLifetime"] = "00:20:00"
        }).Build();
        var options = Bind(configuration);
        Assert.Equal(TimeSpan.FromMinutes(30), options.OAuth.AccessTokenLifetime);
        Assert.Equal(TimeSpan.FromMinutes(2), options.OAuth.AuthorizationCodeLifetime);
        Assert.Equal(TimeSpan.FromMinutes(20), options.OAuth.InteractionLifetime);
        Assert.Equal(TimeSpan.FromHours(12), options.OAuth.Human.MaxAuthenticationAge);
        Assert.Equal(TimeSpan.FromDays(15), options.OAuth.Human.ConnectionLifetime);
        Assert.Equal(TimeSpan.FromDays(2), options.OAuth.Human.InactivityExpiry);
        Assert.Equal(TimeSpan.FromMinutes(10), options.OAuth.Human.MinimumAuthenticationAge);
        Assert.Equal(TimeSpan.FromDays(3), options.OAuth.Human.MaximumAuthenticationAge);
        Assert.Equal(TimeSpan.FromHours(2), options.OAuth.Human.MinimumLifetime);
        Assert.Equal(TimeSpan.FromDays(60), options.OAuth.Human.MaximumLifetime);
        Assert.Equal(TimeSpan.FromDays(10), options.OAuth.Human.MaximumInactivity);
        Assert.Equal(64, options.OAuth.Assertions.MaximumJtiLength);
        Assert.Equal(TimeSpan.FromSeconds(45), options.OAuth.Assertions.MaximumLifetime);
        Assert.Equal(TimeSpan.FromSeconds(5), options.OAuth.Assertions.MaximumFutureIssue);
        Assert.Equal(TimeSpan.FromMinutes(1), options.OAuth.Assertions.MaximumPastIssue);
        Assert.False(options.ApiKeys.PersonalKeysEnabledByDefault);
        Assert.Equal(TimeSpan.FromDays(30), options.ApiKeys.PersonalDefaultLifetime);
        Assert.Equal(TimeSpan.FromDays(180), options.ApiKeys.PersonalMaximumLifetime);
        Assert.Equal(12, options.ApiKeys.MaximumActiveKeysPerActor);
        Assert.Equal(TimeSpan.FromSeconds(30), options.OAuth.Dpop.ProofMaximumAge);
        Assert.Equal(TimeSpan.FromSeconds(2), options.OAuth.Dpop.ProofMaximumFutureSkew);
        Assert.Equal(1000, options.OAuth.Dpop.ResourceReplayCacheEntries);
        Assert.Equal(TimeSpan.FromMinutes(1), options.Maintenance.Interval);
        Assert.Equal(20, options.Maintenance.BatchSize);
        Assert.Equal(3, options.Maintenance.MaximumBatchesPerRun);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Maintenance.RunBudget);
        Assert.Equal(TimeSpan.FromDays(2), options.Maintenance.RetentionMargin);
        Assert.Equal(TimeSpan.FromDays(60), options.Maintenance.LongestIssuedRefreshLifetime);
        Assert.Equal(TimeSpan.FromSeconds(3), options.OAuth.LockTimeout);
        Assert.Equal(TimeSpan.FromSeconds(7), options.OAuth.CommitTimeout);
    }

    [Theory]
    [InlineData("Identity:OAuth:Human:InactivityExpiry", "0")]
    [InlineData("Identity:OAuth:Assertions:MaximumJtiLength", "129")]
    [InlineData("Identity:OAuth:Dpop:ResourceReplayCacheEntries", "999")]
    [InlineData("Identity:OAuth:Dpop:ProofMaximumAge", "00:00:09")]
    [InlineData("Identity:ApiKeys:PersonalMaximumLifetime", "1.00:00:00")]
    [InlineData("Identity:OAuth:Maintenance:BatchSize", "0")]
    [InlineData("Identity:OAuth:Maintenance:LongestIssuedRefreshLifetime", "1.00:00:00")]
    [InlineData("Identity:OAuth:LockTimeout", "0")]
    [InlineData("Identity:OAuth:CommitTimeout", "invalid")]
    public void Invalid_nested_limits_and_timeouts_are_rejected(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddConfiguration(Configuration()).AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        var error = Record.Exception(() => Bind(configuration));
        Assert.True(error is InvalidOperationException or OptionsValidationException, error?.ToString());
    }

    private static OAuthTestSettings Bind(IConfiguration configuration) => Issuer(configuration, development: false);

    // The settings an issuer binds from its sections, validated by the validators its components register: the maintenance retention against the
    // OAuth lifetimes and the development-only client metadata options against the host environment. The issuer slice is built without starting,
    // with the profile files it reads; its connection strings are never used.
    private static OAuthTestSettings Issuer(IConfiguration configuration, bool development)
    {
        using var files = new ProfileFiles();
        var values = new Dictionary<string, string?>(files.Configuration())
        {
            ["ConnectionStrings:Corfedo"] = "Host=unused", ["ConnectionStrings:Authentication"] = "Host=unused",
            ["Hosting:Mode"] = "SingleTenant", ["Hosting:PublicOrigin"] = "https://localhost/"
        };
        foreach (var (key, value) in configuration.AsEnumerable()) if (value is not null) values[key] = value;
        using var host = ProfileHost.BuildWebSlice("issuer", root => root.Requires<OAuthIssuer>().Requires<OperationCatalogueComponent>(), values,
            environment: development ? Environments.Development : Environments.Production);
        return new()
        {
            OAuth = host.Services.GetRequiredService<IOptions<OAuthSettings>>().Value, ApiKeys = host.Services.GetRequiredService<IOptions<ApiKeyLimits>>().Value,
            Maintenance = host.Services.GetRequiredService<IOptions<OAuthMaintenanceOptions>>().Value,
            ClientMetadata = host.Services.GetRequiredService<IOptions<ClientMetadataOptions>>().Value
        };
    }
}
