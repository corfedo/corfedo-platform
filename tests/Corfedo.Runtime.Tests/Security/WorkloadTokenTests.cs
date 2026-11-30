using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Time;
using Corfedo.Testing.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Runtime.Tests.Security;

public sealed class WorkloadTokenTests : IDisposable
{
    private static readonly Dictionary<string, IReadOnlyList<PlatformRole>> Profiles = new()
    {
        ["web"] = [PlatformRole.Web], ["gateway"] = [PlatformRole.Gateway], ["mcp-gateway"] = [PlatformRole.Mcp, PlatformRole.Gateway]
    };

    private readonly TestCertificates _certificates = new(freshAuthority: true);
    private readonly TestTimeProvider _time = new();
    private readonly WorkloadFiles _files;
    private readonly WorkloadCredentials _credentials;

    public WorkloadTokenTests()
    {
        _files = new WorkloadFiles(_certificates, "gateway");
        _credentials = _files.Credentials(_time);
    }

    public void Dispose() { _credentials.Dispose(); _files.Dispose(); _certificates.Dispose(); }

    private WorkloadTrust Trust(WorkloadCallerAuthentication authentication = WorkloadCallerAuthentication.Token, WorkloadTokenCache? cache = null) =>
        new(_credentials, Profiles, authentication, new InvocationLifetimeOptions(), _time, cache);

    private static WorkloadIdentity Identity(X509Certificate2 certificate, string profile = "web", params X509Certificate2[] intermediates) =>
        new(certificate, intermediates, TestCertificates.TrustDomain, profile);

    [Fact]
    public async Task A_token_signed_with_a_workload_key_admits_its_role_for_the_named_owner()
    {
        using var web = _certificates.IssueProfile("web");
        var admission = await Trust().AdmitAsync(WorkloadTokens.Create(Identity(web), PlatformRole.Web, PlatformRole.Gateway, _time.GetUtcNow()), null, PlatformRole.Gateway);

        Assert.Equal(PlatformRole.Web, admission.Caller.Role);
        Assert.True(admission.Caller.Remote);
        Assert.Equal("web", admission.Profile);
        Assert.Equal(web.Thumbprint, admission.Certificate.Thumbprint);
    }

    [Fact]
    public async Task Rsa_keys_sign_with_rs256_and_intermediates_travel_in_x5c()
    {
        using var intermediate = _certificates.IssueIntermediate();
        using var web = _certificates.IssueProfile("web", rsa: true, issuer: intermediate);
        var token = WorkloadTokens.Create(Identity(web, "web", intermediate), PlatformRole.Web, PlatformRole.Gateway, _time.GetUtcNow());

        Assert.Equal("RS256", new JsonWebToken(token).Alg);
        Assert.True(new JsonWebToken(token).TryGetHeaderValue<string[]>("x5c", out var chain) && chain.Length == 2);
        var admission = await Trust().AdmitAsync(token, null, PlatformRole.Gateway);
        Assert.Equal(PlatformRole.Web, admission.Caller.Role);
        // Stream re-checks and the handshake chain through the intermediates the caller sent.
        Assert.True(Trust().Current(admission));
        var mutual = Trust(WorkloadCallerAuthentication.Certificate);
        Assert.True(mutual.AdmitsConnection(web, [intermediate]));
        Assert.False(mutual.AdmitsConnection(web, []));
        Assert.True(mutual.Current(await mutual.AdmitAsync(token, WorkloadTrust.Connection(web, null), PlatformRole.Gateway)));
    }

    [Fact]
    public async Task Each_failed_validation_step_is_unauthenticated()
    {
        using var web = _certificates.IssueProfile("web");
        using var other = new TestCertificates(freshAuthority: true);
        using var foreign = other.IssueProfile("web");
        using var otherDomain = _certificates.IssueProfile("web", trustDomain: "elsewhere.test");
        using var undeclared = _certificates.IssueProfile("unknown");
        using var badPath = _certificates.IssueProfile("web", uris: ["spiffe://corfedo.test/ns/default/sa/web"]);
        var now = _time.GetUtcNow();
        var trust = Trust();

        // A root inside x5c is not a trust anchor.
        Assert.Contains("not trusted", (await Rejected(trust, Craft(foreign, chain: [foreign, other.Root]))).Message);
        Assert.Contains("trust domain elsewhere.test", (await Rejected(trust,
            WorkloadTokens.Create(new WorkloadIdentity(otherDomain, [], "elsewhere.test", "web"), PlatformRole.Web, PlatformRole.Gateway, now))).Message);
        Assert.Contains("undeclared profile", (await Rejected(trust, Craft(undeclared, subject: "spiffe://corfedo.test/profile/unknown"))).Message);
        Assert.Contains("/profile/<name>", (await Rejected(trust, Craft(badPath, subject: "spiffe://corfedo.test/ns/default/sa/web"))).Message);
        Assert.Contains("not a sending role", (await Rejected(trust, WorkloadTokens.Create(Identity(web), PlatformRole.Mcp, PlatformRole.Gateway, now))).Message);
        Assert.Contains("another owner", (await Rejected(trust, WorkloadTokens.Create(Identity(web), PlatformRole.Web, PlatformRole.AiApi, now))).Message);
        Assert.Contains("expired", (await Rejected(trust,
            WorkloadTokens.Create(Identity(web), PlatformRole.Web, PlatformRole.Gateway, now - TimeSpan.FromMinutes(6)))).Message);
        Assert.Contains("lifetime is too long", (await Rejected(trust,
            Craft(web, issued: now, expires: now + TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1)))).Message);
        using var ending = _certificates.IssueProfile("web", notAfter: now + TimeSpan.FromMinutes(2));
        Assert.Contains("lifetime is too long", (await Rejected(trust, Craft(ending, issued: now, expires: now + TimeSpan.FromMinutes(3)))).Message);
        Assert.Contains("in the future", (await Rejected(trust, Craft(web, issued: now + TimeSpan.FromSeconds(10), expires: now + TimeSpan.FromMinutes(1)))).Message);
        Assert.Contains("subject", (await Rejected(trust, Craft(web, subject: "spiffe://corfedo.test/profile/gateway"))).Message);
        Assert.Contains("type or algorithm", (await Rejected(trust, Craft(web, type: "JWT"))).Message);
        Assert.Contains("signature", (await Rejected(trust, Craft(web, signer: foreign))).Message);
        await Rejected(trust, "not.a.token");
        await Rejected(trust, null);
    }

    [Fact]
    public async Task With_certificate_authentication_a_token_must_be_bound_to_the_connection_certificate()
    {
        using var web = _certificates.IssueProfile("web");
        using var mcp = _certificates.IssueProfile("mcp-gateway");
        var trust = Trust(WorkloadCallerAuthentication.Certificate);
        var token = WorkloadTokens.Create(Identity(web), PlatformRole.Web, PlatformRole.Gateway, _time.GetUtcNow());

        Assert.Equal(PlatformRole.Web, (await trust.AdmitAsync(token, WorkloadTrust.Connection(web, null), PlatformRole.Gateway)).Caller.Role);
        await Rejected(trust, token, WorkloadTrust.Connection(mcp, null));
        await Rejected(trust, token, null);
        // Several roles of one profile may share a connection; the role comes from each call's token.
        var asMcp = WorkloadTokens.Create(Identity(mcp, "mcp-gateway"), PlatformRole.Mcp, PlatformRole.Gateway, _time.GetUtcNow());
        Assert.Equal(PlatformRole.Mcp, (await trust.AdmitAsync(asMcp, WorkloadTrust.Connection(mcp, null), PlatformRole.Gateway)).Caller.Role);
    }

    [Theory]
    [InlineData("ca")]
    [InlineData("keyCertSign")]
    [InlineData("cRLSign")]
    [InlineData("noDigitalSignature")]
    [InlineData("serverOnly")]
    [InlineData("clientOnly")]
    [InlineData("noUri")]
    [InlineData("twoUris")]
    public async Task Leaf_rule_violations_are_rejected(string violation)
    {
        using var leaf = violation switch
        {
            "ca" => _certificates.IssueProfile("web", certificateAuthority: true),
            "keyCertSign" => _certificates.IssueProfile("web", keyUsage: X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign),
            "cRLSign" => _certificates.IssueProfile("web", keyUsage: X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.CrlSign),
            "noDigitalSignature" => _certificates.IssueProfile("web", keyUsage: X509KeyUsageFlags.KeyEncipherment),
            "serverOnly" => _certificates.IssueProfile("web", extendedUsages: [WorkloadCertificates.ServerAuthentication]),
            "clientOnly" => _certificates.IssueProfile("web", extendedUsages: [WorkloadCertificates.ClientAuthentication]),
            "noUri" => _certificates.IssueProfile("web", uris: []),
            _ => _certificates.IssueProfile("web", uris: ["spiffe://corfedo.test/profile/web", "spiffe://corfedo.test/profile/gateway"])
        };

        Assert.Null(WorkloadCertificates.Profile(leaf, TestCertificates.TrustDomain, out var problem));
        Assert.NotNull(problem);
        await Rejected(Trust(), Craft(leaf));
        Assert.False(Trust(WorkloadCallerAuthentication.Certificate).AdmitsConnection(leaf, []));
    }

    // An engine node's certificate under the same CA names no platform profile, so the internal listener refuses it at the handshake.
    [Fact]
    public void Engine_certificates_are_refused_on_the_internal_listener()
    {
        using var engine = _certificates.IssueEngine("search", "dev-search");
        Assert.Null(WorkloadCertificates.Profile(engine, TestCertificates.TrustDomain, out _));
        Assert.False(Trust(WorkloadCallerAuthentication.Certificate).AdmitsConnection(engine, []));
        Assert.False(Trust().AdmitsConnection(engine, []));
    }

    [Fact]
    public async Task Without_extended_key_usage_a_leaf_meets_the_rules()
    {
        using var leaf = _certificates.IssueProfile("web", omitExtendedUsages: true);

        Assert.Equal("web", WorkloadCertificates.Profile(leaf, TestCertificates.TrustDomain, out _));
        Assert.Equal(PlatformRole.Web, (await Trust().AdmitAsync(Craft(leaf), null, PlatformRole.Gateway)).Caller.Role);
    }

    [Fact]
    public async Task Oversized_tokens_and_chains_are_rejected_before_their_certificates_are_decoded()
    {
        using var web = _certificates.IssueProfile("web");
        var trust = Trust();

        var large = Craft(web, extra: new string('a', WorkloadTokenValidator.MaximumBytes));
        Assert.Contains("too large", (await Rejected(trust, large)).Message);
        var undecodable = new string('!', WorkloadTokenValidator.MaximumCertificateBytes / 3 * 4 + 8);
        Assert.Contains("chain is missing or too large", (await Rejected(trust, Craft(web, rawChain: [undecodable]))).Message);
        var chain = Enumerable.Repeat(Convert.ToBase64String(web.RawData), WorkloadTokenValidator.MaximumChain + 1).ToArray();
        Assert.Contains("chain is missing or too large", (await Rejected(trust, Craft(web, rawChain: chain))).Message);
        Assert.Contains("malformed", (await Rejected(trust, Craft(web, rawChain: ["!!!!"]))).Message);
    }

    [Fact]
    public async Task Only_admitted_tokens_are_cached_and_the_cache_is_bounded()
    {
        using var web = _certificates.IssueProfile("web");
        using var mcp = _certificates.IssueProfile("mcp-gateway");
        var cache = new WorkloadTokenCache(capacity: 2);
        var trust = Trust(cache: cache);
        var now = _time.GetUtcNow();

        await Rejected(trust, Craft(web, issued: now, expires: now + TimeSpan.FromDays(365)));
        Assert.Equal(0, cache.Count);
        await trust.AdmitAsync(WorkloadTokens.Create(Identity(web), PlatformRole.Web, PlatformRole.Gateway, now), null, PlatformRole.Gateway);
        await trust.AdmitAsync(WorkloadTokens.Create(Identity(mcp, "mcp-gateway"), PlatformRole.Mcp, PlatformRole.Gateway, now), null, PlatformRole.Gateway);
        // A full cache validates without caching.
        var fourth = Craft(web, issued: now - TimeSpan.FromSeconds(1), expires: now + TimeSpan.FromMinutes(2));
        Assert.Equal(PlatformRole.Web, (await trust.AdmitAsync(fourth, null, PlatformRole.Gateway)).Caller.Role);
        Assert.Equal(2, cache.Count);
        Assert.Equal(10_000, WorkloadTokenCache.Capacity);
    }

    [Fact]
    public async Task A_cached_token_is_checked_again_on_every_call()
    {
        using var web = _certificates.IssueProfile("web");
        var trust = Trust();
        var token = WorkloadTokens.Create(Identity(web), PlatformRole.Web, PlatformRole.Gateway, _time.GetUtcNow());
        await trust.AdmitAsync(token, null, PlatformRole.Gateway);

        await Rejected(trust, token, owner: PlatformRole.AiApi);
        _time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(2));
        await Rejected(trust, token);
    }

    [Fact]
    public async Task A_cached_token_is_validated_again_under_a_new_trust_set()
    {
        using var web = _certificates.IssueProfile("web");
        var trust = Trust();
        var token = WorkloadTokens.Create(Identity(web), PlatformRole.Web, PlatformRole.Gateway, _time.GetUtcNow());
        await trust.AdmitAsync(token, null, PlatformRole.Gateway);
        using var replacement = new TestCertificates(freshAuthority: true);

        _files.WriteAuthorities(_certificates.Root, replacement.Root);
        _credentials.Poll();
        Assert.Equal(PlatformRole.Web, (await trust.AdmitAsync(token, null, PlatformRole.Gateway)).Caller.Role);
        _files.WriteAuthorities(replacement.Root);
        _credentials.Poll();
        await Rejected(trust, token);
    }

    private static async Task<OperationFailure> Rejected(WorkloadTrust trust, string? token, WorkloadConnection? connection = null,
        PlatformRole owner = PlatformRole.Gateway)
    {
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await trust.AdmitAsync(token, connection, owner));
        Assert.Equal(FailureCode.Unauthenticated, failure.Code);
        return failure;
    }

    // A token written field by field, for the claims and headers WorkloadTokens.Create never writes.
    private string Craft(X509Certificate2 leaf, X509Certificate2[]? chain = null, string[]? rawChain = null, string? subject = null,
        DateTimeOffset? issued = null, DateTimeOffset? expires = null, string type = WorkloadTokens.Type, X509Certificate2? signer = null,
        string role = "web", string? extra = null)
    {
        var now = _time.GetUtcNow();
        signer ??= leaf;
        var ec = signer.GetECDsaPrivateKey();
        SecurityKey key = ec is not null ? new ECDsaSecurityKey(ec) : new RsaSecurityKey(signer.GetRSAPrivateKey());
        var claims = new Dictionary<string, object>
        {
            ["sub"] = subject ?? "spiffe://corfedo.test/profile/web", ["corfedo_role"] = role,
            ["iat"] = (issued ?? now).ToUnixTimeSeconds(), ["exp"] = (expires ?? now + TimeSpan.FromMinutes(1)).ToUnixTimeSeconds()
        };
        if (extra is not null) claims["extra"] = extra;
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            TokenType = type, SigningCredentials = new(key, ec is not null ? SecurityAlgorithms.EcdsaSha256 : SecurityAlgorithms.RsaSha256),
            AdditionalHeaderClaims = new Dictionary<string, object> { ["x5c"] = rawChain ?? (chain ?? [leaf]).Select(c => Convert.ToBase64String(c.RawData)).ToArray() },
            Claims = claims, Audience = "spiffe://corfedo.test/owner/gateway"
        });
    }
}

/// <summary>The workload credential files of a test process in a temporary directory: its CA bundle, certificate and key.</summary>
internal sealed class WorkloadFiles : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("corfedo-workload-").FullName;
    private readonly string _profile;

    public WorkloadFiles(TestCertificates certificates, string profile)
    {
        _profile = profile;
        WriteAuthorities(certificates.Root);
        using var identity = certificates.IssueProfile(profile);
        WriteIdentity(identity);
    }

    public string Authorities => Path.Combine(_directory, "ca.crt");
    public string Certificate => Path.Combine(_directory, "workload.crt");
    public string Key => Path.Combine(_directory, "workload.key");

    public void WriteAuthorities(params X509Certificate2[] authorities) =>
        File.WriteAllText(Authorities, string.Concat(authorities.Select(authority => authority.ExportCertificatePem() + "\n")));

    public void WriteIdentity(X509Certificate2 certificate, params X509Certificate2[] intermediates) =>
        TestCertificates.WritePem(certificate, Certificate, Key, intermediates);

    public WorkloadCredentials Credentials(TimeProvider time, NullLogger<WorkloadCredentials>? logger = null) => new(new()
    {
        TrustDomain = TestCertificates.TrustDomain, CertificateAuthorities = Authorities, Certificate = Certificate, Key = Key, ServedProfile = _profile
    }, time, logger ?? NullLogger<WorkloadCredentials>.Instance);

    public void Dispose() => Directory.Delete(_directory, true);
}
