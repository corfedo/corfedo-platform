using System.Net;
using Corfedo.Channel.Integrations.Slack;
using Corfedo.Channel.Integrations.Teams;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Features.Integrations.Teams.Client;

namespace Corfedo.Channel.Integrations.Tests.Sends;

/// <summary>
/// Which failures of a send mean that the provider did not take the message, so an at-most-once send may be sent later, and which leave its
/// outcome unknown, so it is not sent again.
/// </summary>
public sealed class SendOutcomeTests
{
    public static TheoryData<string, Exception, bool> Slack => new()
    {
        { "an error Slack answered", new SlackCallFailure("channel_not_found", "refused"), true },
        { "a rate limit", new SlackCallFailure(SlackCallFailure.RateLimited, "rate limited", TimeSpan.FromSeconds(1)), true },
        { "a rejected token", new SlackCallFailure("invalid_auth", "refused"), true },
        { "a request Slack did not receive in full", new SlackCallFailure("request_timeout", "refused"), true },
        { "an HTTP 404", Unreachable(new HttpRequestException("not found", null, HttpStatusCode.NotFound)), true },
        { "a name that did not resolve", Unreachable(new HttpRequestException(HttpRequestError.NameResolutionError)), true },
        { "a connection that was not made", Unreachable(new HttpRequestException(HttpRequestError.ConnectionError)), true },
        { "a TLS session that was not made", Unreachable(new HttpRequestException(HttpRequestError.SecureConnectionError)), true },
        { "internal_error", new SlackCallFailure("internal_error", "refused"), false },
        { "fatal_error", new SlackCallFailure("fatal_error", "refused"), false },
        { "an answer without an error code, as SlackNet names it", new SlackCallFailure("unknown", "refused"), false },
        { "an answer without an error code, as the client names it", new SlackCallFailure("error", "refused"), false },
        { "an answer with an empty error code", new SlackCallFailure("", "refused"), false },
        { "an HTTP 502", Unreachable(new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway)), false },
        { "a response that ended early", Unreachable(new HttpRequestException(HttpRequestError.ResponseEnded)), false },
        { "a timeout", Unreachable(new TaskCanceledException("timed out", new TimeoutException())), false },
        { "a response that could not be read", Unreachable(new IOException("reset")), false },
        { "a failure that is not Slack's", new InvalidOperationException(), false }
    };

    public static TheoryData<string, Exception, bool> Teams => new()
    {
        { "a refusal", new TeamsRefusal(HttpStatusCode.Forbidden, "Forbidden", "refused", null), true },
        { "throttling", new TeamsRefusal(HttpStatusCode.TooManyRequests, null, "throttled", TimeSpan.FromSeconds(1)), true },
        { "a rejected token", new TeamsRefusal(HttpStatusCode.Unauthorized, null, "unauthorized", null), true },
        { "a redirect", new TeamsRefusal(HttpStatusCode.Found, null, "moved", null), true },
        { "no token from Entra", new TeamsEntraFailure("invalid_client", "refused"), true },
        { "a connection that was not made", new HttpRequestException(HttpRequestError.ConnectionError), true },
        { "a name that did not resolve", new HttpRequestException(HttpRequestError.NameResolutionError), true },
        { "a server error", new TeamsRefusal(HttpStatusCode.BadGateway, null, "failed", null), false },
        { "an answer without the expected content", new TeamsRefusal(HttpStatusCode.OK, null, "no ID", null), false },
        { "a response that ended early", new HttpRequestException(HttpRequestError.ResponseEnded), false },
        { "a timeout", new TaskCanceledException("timed out", new TimeoutException()), false },
        { "a failure that is not Teams'", new InvalidOperationException(), false }
    };

    [Theory]
    [MemberData(nameof(Slack))]
    public void Slack_did_not_take_a_send_only_when_it_answered_so_or_the_request_was_never_sent(string failure, Exception error, bool notTaken) =>
        Assert.True(SlackSends.NotTaken(error) == notTaken, failure);

    [Theory]
    [MemberData(nameof(Teams))]
    public void Teams_did_not_take_a_send_only_when_it_answered_so_or_the_request_was_never_sent(string failure, Exception error, bool notTaken) =>
        Assert.True(TeamsSends.NotTaken(error) == notTaken, failure);

    private static SlackCallFailure Unreachable(Exception inner) => new(SlackCallFailure.Unreachable, "Slack could not be reached.", inner: inner);
}
