using Corfedo.Runtime.Security;
using Corfedo.Testing.Transport;

namespace Corfedo.Runtime.Tests.Security;

public sealed class WorkloadCredentialsTests : IDisposable
{
    private readonly TestCertificates _certificates = new(freshAuthority: true);
    private readonly WorkloadFiles _files;

    public WorkloadCredentialsTests() => _files = new WorkloadFiles(_certificates, "web");

    public void Dispose() { _files.Dispose(); _certificates.Dispose(); }

    [Theory]
    [InlineData("profile")]
    [InlineData("domain")]
    [InlineData("issuer")]
    [InlineData("uri")]
    [InlineData("leaf")]
    public void An_identity_that_breaks_a_rule_fails_startup(string violation)
    {
        using var other = new TestCertificates(freshAuthority: true);
        using var certificate = violation switch
        {
            "profile" => _certificates.IssueProfile("gateway"),
            "domain" => _certificates.IssueProfile("web", trustDomain: "elsewhere.test"),
            "issuer" => other.IssueProfile("web"),
            "uri" => _certificates.IssueProfile("web", uris: []),
            _ => _certificates.IssueProfile("web", extendedUsages: [WorkloadCertificates.ClientAuthentication])
        };
        _files.WriteIdentity(certificate);

        Assert.Throws<InvalidOperationException>(() => _files.Credentials(TimeProvider.System));
    }

    [Fact]
    public void A_renewed_identity_takes_effect_and_an_invalid_update_keeps_the_previous_one()
    {
        using var credentials = _files.Credentials(TimeProvider.System);
        var changes = new List<WorkloadCredentialChange>();
        credentials.Changed += changes.Add;
        using var renewed = _certificates.IssueProfile("web");
        _files.WriteIdentity(renewed);
        credentials.Poll();

        Assert.Equal(renewed.Thumbprint, credentials.Identity.Certificate.Thumbprint);
        Assert.Equal([WorkloadCredentialChange.Identity], changes);
        Assert.Empty(credentials.Problems);

        using var wrong = _certificates.IssueProfile("gateway");
        _files.WriteIdentity(wrong);
        credentials.Poll();

        Assert.Equal(renewed.Thumbprint, credentials.Identity.Certificate.Thumbprint);
        Assert.Equal([WorkloadCredentialChange.Identity], changes);
        Assert.Equal("identity", Assert.Single(credentials.Problems).Set);
        Assert.True(Unready(credentials));
    }

    [Fact]
    public void Removing_the_CA_of_the_own_certificate_takes_effect_and_makes_the_process_unready()
    {
        using var credentials = _files.Credentials(TimeProvider.System);
        var changes = new List<WorkloadCredentialChange>();
        credentials.Changed += changes.Add;
        using var replacement = new TestCertificates(freshAuthority: true);

        _files.WriteAuthorities(_certificates.Root, replacement.Root);
        credentials.Poll();
        Assert.Equal(2, credentials.Trust.Generation);
        Assert.False(Unready(credentials));

        _files.WriteAuthorities(replacement.Root);
        credentials.Poll();

        Assert.Equal([WorkloadCredentialChange.TrustAdded, WorkloadCredentialChange.TrustRemoved], changes);
        Assert.Equal(3, credentials.Trust.Generation);
        Assert.Equal(replacement.Root.Thumbprint, Assert.Single(credentials.Trust.Authorities).Thumbprint);
        Assert.Contains("not issued under", Assert.Single(credentials.Problems).Detail);
        Assert.True(Unready(credentials));

        using var reissued = replacement.IssueProfile("web");
        _files.WriteIdentity(reissued);
        credentials.Poll();
        Assert.Empty(credentials.Problems);
    }

    [Fact]
    public void A_trust_update_without_a_CA_certificate_keeps_the_previous_trust_set()
    {
        using var credentials = _files.Credentials(TimeProvider.System);
        using var leaf = _certificates.IssueProfile("web");

        _files.WriteAuthorities(leaf);
        credentials.Poll();

        Assert.Equal(1, credentials.Trust.Generation);
        Assert.Equal("trust", Assert.Single(credentials.Problems).Set);
    }

    private static bool Unready(WorkloadCredentials credentials) => credentials.Problems.Count > 0
        && credentials.ReadAsync(TestContext.Current.CancellationToken) is { IsCompletedSuccessfully: true, Result: { Unready: true, Name: "workload" } };
}
