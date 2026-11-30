using Corfedo.Contracts.Execution;
using Corfedo.Identity.SignIn;

namespace Corfedo.Identity.Tests.SignIn;

public sealed class IssuerEgressTests
{
    // A strict deployment calls issuers only by host name, over HTTPS, at public addresses, checked on the addresses actually connected to.
    [Fact]
    public async Task Strict_egress_refuses_private_and_literal_issuers_before_connecting()
    {
        var strict = new IssuerEgress();
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => strict.RequireAllowed(new Uri("https://10.0.0.5/realms/a"))).Code);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => strict.RequireAllowed(new Uri("http://issuer.example.test"))).Code);
        strict.RequireAllowed(new Uri("https://localhost/realms/a"));
        using var http = new IssuerHttp(strict);
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => http.Client.GetAsync("https://localhost:9/.well-known/openid-configuration",
            TestContext.Current.CancellationToken));
        Assert.Contains("does not call", refused.Message + refused.InnerException?.Message);
        var privateNetwork = new IssuerEgress { Mode = IssuerEgressMode.AllowPrivateNetwork };
        privateNetwork.RequireAllowed(new Uri("https://10.0.0.5/realms/a"));
        // Every mode calls issuers over HTTPS only.
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => privateNetwork.RequireAllowed(new Uri("http://127.0.0.1:8080/realms/a"))).Code);
    }
}
