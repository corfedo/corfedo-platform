using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Corfedo.Testing.Teams;

/// <summary>
/// Posts activities to a bot's messaging endpoint as the Bot Connector does: with a bearer token signed by a Bot Framework key that
/// <c>login.botframework.com</c>'s metadata lists, issued by <c>https://api.botframework.com</c>, for the bot's application ID, with
/// the activity's <c>serviceUrl</c> in its <c>serviceurl</c> claim. An activity answered with a 5xx status is delivered once more
/// with the same ID; a second failure, a 4xx status or a slow acknowledgement is not retried (observed in a live tenant).
/// </summary>
public sealed class TeamsIngressDriver(HttpClient http, TeamsFake fake)
{
    /// <summary>Teams redelivered about 350 ms after the failed attempt; tests usually shorten it.</summary>
    public TimeSpan RedeliveryDelay { get; init; } = TimeSpan.Zero;

    public async Task<TeamsDelivery> SendAsync(Uri endpoint, TeamsBot bot, JsonObject activity, TeamsSigning? signing = null, CancellationToken cancellationToken = default)
    {
        signing ??= TeamsSigning.Valid;
        var body = activity.ToJsonString();
        var serviceUrl = TeamsFake.Text(activity, "serviceUrl") ?? "";
        var attempts = new List<TeamsDeliveryAttempt>();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(RedeliveryDelay, fake.Time, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (!signing.NoToken) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fake.SignIngressToken(bot.AppId, serviceUrl, signing));
            try
            {
                using var response = await http.SendAsync(request, cancellationToken);
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                attempts.Add(new TeamsDeliveryAttempt(attempt, (int)response.StatusCode, text));
                if ((int)response.StatusCode < 500) break;
            }
            catch (HttpRequestException)
            {
                attempts.Add(new TeamsDeliveryAttempt(attempt, null, null));
                break;
            }
        }
        return new TeamsDelivery(attempts);
    }
}
