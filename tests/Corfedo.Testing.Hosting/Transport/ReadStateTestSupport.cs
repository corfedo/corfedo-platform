using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Testing.Hosting.Transport;

public static class ReadStateTestSupport
{
    // Fixture mutations model the transaction's matching authority announcement explicitly.

    public static async Task WaitForFeedAsync(this AccessTransport transport, Corfedo.Testing.Identity.IdentityFixture identity)
    {
        await using var db = identity.SystemDb();
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
        var clock = transport.Services.GetRequiredService<Corfedo.Runtime.Changes.ChangeFeedClock>();
        await Eventual.UntilAsync(() => Task.FromResult(clock.AppliedThrough >= now), "committed feed application");
    }

}
