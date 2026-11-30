using System.Net;
using System.Net.Http.Headers;
using Corfedo.Features.Integrations.Teams.Client;
using ConnectorRefusal = Corfedo.Features.Integrations.Teams.Client.TeamsRefusal;

namespace Corfedo.Features.Tests.Integrations.Teams.Client;

/// <summary>A refused Bot Connector response becomes a <see cref="ConnectorRefusal"/> with its status, whatever its body holds.</summary>
public sealed class TeamsRefusalsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("""{"error":{"code":"BotThrottled","message":"Too many requests."}}""", "BotThrottled", "Too many requests.")]
    [InlineData("""{"error":"Too many requests"}""", null, "")]
    [InlineData("""{"error":{"code":429,"message":["Too many requests"]}}""", null, "")]
    [InlineData("""["Too many requests"]""", null, "")]
    [InlineData("<html>Too many requests</html>", null, "")]
    [InlineData("", null, "")]
    public async Task A_refusal_keeps_its_status_and_retry_after_when_its_error_details_are_missing_or_malformed(string body, string? code, string reason)
    {
        using var client = new HttpMessageInvoker(new TeamsRefusals { InnerHandler = new Refusing(body) });

        var refusal = await Assert.ThrowsAsync<ConnectorRefusal>(() =>
            client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://teams.example/v3/conversations"), Ct));

        Assert.Equal((HttpStatusCode.TooManyRequests, code, reason, TimeSpan.FromSeconds(2)),
            (refusal.Status, refusal.Code, refusal.Reason, refusal.RetryAfter));
    }

    private sealed class Refusing(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(body) };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
            return Task.FromResult(response);
        }
    }
}
