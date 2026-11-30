namespace Corfedo.Features.Integrations.Inbox;

/// <summary>
/// When a recorded request that has no result is no longer processed: <see cref="Abandoned"/> after it was received. Integration delivery's
/// processing schedule ends within it, so a request still being retried is not taken for abandoned; delivery health and the release of
/// sessions count such a request as abandoned, and a claim of it ends its processing without running it.
/// </summary>
public static class IntegrationInboundSchedule
{
    public static readonly TimeSpan Abandoned = TimeSpan.FromMinutes(9);
}
