using Corfedo.Identity.OAuth.ClientMetadata;

namespace Corfedo.Identity.Tests.OAuth.ClientMetadata;

[Trait("Category", "Unit")]
public sealed class ClientMetadataOptionsTests
{
    [Fact]
    public void Defaults_are_valid_in_production() => new ClientMetadataOptions().Validate();

    [Fact]
    public void Private_networks_and_additional_roots_are_development_only()
    {
        using var root = TestCertificate();
        var privateNetwork = new ClientMetadataOptions { AllowPrivateNetwork = true };
        var roots = new ClientMetadataOptions { TrustedRoots = [root] };

        Assert.Throws<InvalidOperationException>(() => privateNetwork.ValidateEnvironment(development: false));
        Assert.Throws<InvalidOperationException>(() => roots.ValidateEnvironment(development: false));
        privateNetwork.ValidateEnvironment(development: true);
        roots.ValidateEnvironment(development: true);
    }

    public static TheoryData<Action<ClientMetadataOptions>> OutOfBounds => new()
    {
        x => x.MaximumBytes = 0, x => x.MaximumBytes = 64 * 1024 + 1, x => x.FetchTimeout = TimeSpan.Zero, x => x.FetchTimeout = TimeSpan.FromSeconds(31),
        x => x.MinimumCacheLifetime = TimeSpan.Zero, x => x.MaximumCacheLifetime = TimeSpan.FromSeconds(30), x => x.MaximumStaleness = TimeSpan.FromSeconds(-1),
        x => x.FetchesPerHostPerMinute = 0, x => x.NewClientsPerSourcePerHour = 0, x => x.NewClientsPerHour = 0, x => x.NewClientsPerInstallationPerHour = 0,
        x => x.Retention = TimeSpan.FromHours(24)
    };

    [Theory]
    [MemberData(nameof(OutOfBounds))]
    public void Out_of_bounds_limits_and_a_retention_within_the_cache_lifetime_fail(Action<ClientMetadataOptions> change)
    {
        var options = new ClientMetadataOptions();
        change(options);
        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 TestCertificate()
    {
        using var key = System.Security.Cryptography.ECDsa.Create();
        return new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=root", key, System.Security.Cryptography.HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));
    }
}
