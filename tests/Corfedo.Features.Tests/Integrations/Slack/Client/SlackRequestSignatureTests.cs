using System.Text;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Testing.Slack;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

[Trait("Category", "Unit")]
public sealed class SlackRequestSignatureTests
{
    private const string Secret = "8f742231b10e8888abcd99yyyzzz85a5";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_531_420_618);

    [Fact]
    public void A_signature_matches_only_its_secret_body_and_a_timestamp_within_five_minutes()
    {
        const string body = "token=xyzz0WbapA4vBCDEFasx0q6G&team_id=T1DC2JH3J&command=%2Fweather";
        var timestamp = Now.ToUnixTimeSeconds().ToString();
        var signature = SlackIngressDriver.Sign(Secret, timestamp, body);
        bool Verify(string? at, string? signed, string content = body, string secret = Secret, DateTimeOffset? now = null) =>
            SlackRequestSignature.Verify(Encoding.UTF8.GetBytes(secret), at, signed, Encoding.UTF8.GetBytes(content), now ?? Now);

        Assert.True(Verify(timestamp, signature));
        Assert.True(Verify(timestamp, signature, now: Now.AddMinutes(5)));
        Assert.False(Verify(timestamp, signature, now: Now.AddMinutes(5).AddSeconds(1)));
        Assert.False(Verify(timestamp, signature, now: Now.AddMinutes(-5).AddSeconds(-1)));
        Assert.False(Verify(timestamp, signature, content: body + "&x=1"));
        Assert.False(Verify(timestamp, signature, secret: Secret.Replace('8', '9')));
        Assert.False(Verify((Now.ToUnixTimeSeconds() + 1).ToString(), signature));
        foreach (var malformed in new[] { null, "", signature[3..], "v1=" + signature[3..], signature[..^1], signature + "0", "v0=" + new string('z', 64) })
            Assert.False(Verify(timestamp, malformed));
        foreach (var malformed in new[] { null, "", "-1", " 1531420618", "1531420618.5", "99999999999999" })
            Assert.False(Verify(malformed, signature));
    }
}
