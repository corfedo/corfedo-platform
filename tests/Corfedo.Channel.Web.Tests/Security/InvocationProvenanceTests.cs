using System.Net;
using System.Net.Http.Json;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Channel.Web.Tests.Security;

[Trait("Category", "Integration")]
public sealed class InvocationProvenanceTests
{
    // The composed Web process trusts only configured immediate proxies; browser authority ignores spoofed headers, bounds user-agent text and fixes
    // channel/origin to Browser.
    [Theory]
    [InlineData("none")] [InlineData("untrusted")] [InlineData("trusted")]
    public async Task Browser_provenance_uses_only_trusted_forwarded_addresses(string mode)
    {
        var proxies = mode switch { "trusted" => new[] { "127.0.0.1", "::1" }, "untrusted" => ["192.0.2.5"], _ => [] };
        var configuration = proxies.Select((proxy, index) => KeyValuePair.Create($"Hosting:TrustedProxies:{index}", (string?)proxy)).ToDictionary();
        // This endpoint exists only in the test's Web processes.
        await using var f = await WebApi.BrowserFixture.CreateAsync(remote: false, configuration: configuration, map: app =>
            app.MapGet("/web-api/provenance", (HttpContext context) => Results.Json(WebApiSecurity.Authority(context)))
                .WithMetadata(new ChannelAdmission { Channel = InvocationChannel.Browser }));
        await f.LoginAsync();
        var session = await f.SessionAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, f.Address(f.Web.First, "/web-api/provenance"));
        request.Headers.TryAddWithoutValidation("User-Agent", new string('a', 600)); request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        using var response = await f.Web.Browser.SendAsync(request, TestContext.Current.CancellationToken); response.EnsureSuccessStatusCode();
        var authority = (await response.Content.ReadFromJsonAsync<InvocationAuthority>(cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(response.Headers.GetValues("X-Correlation-ID").Single(), authority.Provenance.CorrelationId.ToString("D"));
        Assert.Equal(session.ActorId, authority.ActorId); Assert.Equal(session.SessionId, authority.ContinuityId);
        Assert.Equal(session.SessionId, authority.Provenance.CredentialReference);
        Assert.Equal(512, authority.Provenance.UserAgent!.Length); Assert.Equal(InvocationChannel.Browser, authority.Provenance.Channel); Assert.Equal(authority.Provenance.Channel, authority.Provenance.Origin);
        if (mode == "trusted") Assert.Equal("203.0.113.9", authority.Provenance.NetworkAddress);
        else Assert.True(IPAddress.IsLoopback(IPAddress.Parse(authority.Provenance.NetworkAddress!)));
    }
}
