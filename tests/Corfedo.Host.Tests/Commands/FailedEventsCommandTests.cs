using System.Text.Json;
using Corfedo.Contracts.Repositories;
using Corfedo.Host.Commands;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Integration")]
public sealed class FailedEventsCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A subscriber's failure that is not transient ends the event job as failed at once, and Corfedo Work keeps it. Readiness counts it,
    // and the command counts and pages the failed events of a subscription, discards one by its ID and, once the cause is fixed, reruns
    // the other, which the subscriber then handles.
    [Fact]
    public async Task Failed_events_are_counted_listed_discarded_and_rerun()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var connection = await forge.Identity.Database.CreateRuntimeConnectionAsync();
        var discarded = await CatalogTestData.AddRepositoryAsync(forge.Identity, external: "discarded");
        var rerun = await CatalogTestData.AddRepositoryAsync(forge.Identity, external: "rerun");
        var selected = await ClientConnectionSeed.ConnectionAsync(forge.Identity, forge.Identity.Actor, repositories: [discarded, rerun]);
        await RefuseRemovalsAsync(forge, refuse: true);
        await using var host = await AccessTestHost.BuildAsync(forge.Identity.Database, TestOperations.Gateway, connection: connection);
        await host.StartAsync(Ct);
        try
        {
            await using (var publisher = forge.Identity.SystemDb())
                foreach (var repository in new[] { discarded, rerun })
                    await EventJobs.PublishAsync(host.Services, publisher, new RepositoryDeletionRequested
                        { TenantId = forge.Identity.Tenant, RepositoryId = repository, FenceRevision = 2 }, Ct);
            var subscription = IdentitySubscriptions.DeletionRequested.Key;
            await using (var events = FailedEvents.Open(new(connection), host.Services.GetRequiredService<EventSubscriptions>()))
            {
                var failed = events.GetRequiredService<FailedEvents>();
                await Eventual.UntilAsync(async () => (await failed.CountAsync(Ct))[subscription] == 2, "two failed events", TimeSpan.FromSeconds(30));
                var count = new FailedEventCount(failed, NullLogger<FailedEventCount>.Instance);
                Assert.Null((await count.ReadAsync(Ct)).Detail);
                await ((Microsoft.Extensions.Hosting.IHostedService)count).StartAsync(Ct);
                await ((Microsoft.Extensions.Hosting.IHostedLifecycleService)count).StartedAsync(Ct);
                try
                {
                    await Eventual.UntilAsync(async () => (await count.ReadAsync(Ct)).Detail is 2L, "readiness to count the failed events", TimeSpan.FromSeconds(30));
                    Assert.Equal("failedEvents", (await count.ReadAsync(Ct)).Name);
                }
                finally { await ((Microsoft.Extensions.Hosting.IHostedService)count).StopAsync(CancellationToken.None); }
            }

            using (var counts = await RunAsync(forge, "list", new()))
            {
                var subscriptions = counts.RootElement.GetProperty("Subscriptions").EnumerateArray()
                    .ToDictionary(x => x.GetProperty("Subscription").GetString()!, x => x.GetProperty("Failed").GetInt64());
                Assert.Equal(2, subscriptions[subscription]);
                Assert.Equal(2, subscriptions.Values.Sum());
            }
            var jobs = new List<Guid>();
            FailedEventsCursor? after = null;
            do
            {
                using var page = await RunAsync(forge, "list", new() { Subscription = subscription, Limit = 1, After = after });
                var listed = Assert.Single(page.RootElement.GetProperty("Events").EnumerateArray());
                Assert.Equal(("Failed", "Internal", 1), (listed.GetProperty("Outcome").GetString(), listed.GetProperty("Reason").GetString(),
                    listed.GetProperty("Attempts").GetInt32()));
                jobs.Add(listed.GetProperty("Job").GetGuid());
                after = page.RootElement.GetProperty("Next").Deserialize<FailedEventsCursor>();
            } while (after is not null && jobs.Count < 3);
            Assert.Equal(2, jobs.Distinct().Count());
            var discardedJob = await JobOfAsync(forge, jobs, discarded);
            var rerunJob = jobs.Single(x => x != discardedJob);

            await RunAsync(forge, "discard", new() { Subscription = subscription }, success: false);
            using (var result = await RunAsync(forge, "discard", new() { Subscription = subscription, Jobs = [discardedJob] }))
                Assert.Equal("Discarded", Assert.Single(result.RootElement.EnumerateArray()).GetProperty("Outcome").GetString());
            await RefuseRemovalsAsync(forge, refuse: false);
            using (var result = await RunAsync(forge, "rerun", new() { Subscription = subscription, Jobs = [rerunJob] }))
                Assert.Equal("Rerun", Assert.Single(result.RootElement.EnumerateArray()).GetProperty("Outcome").GetString());
            await Eventual.UntilAsync(async () =>
            {
                await using var db = forge.Identity.TenantDb();
                return await db.ClientConnectionRepositories.Where(x => x.ClientConnectionId == selected.ConnectionId).Select(x => x.RepositoryId)
                    .ToArrayAsync(Ct) is [var only] && only == discarded;
            }, "the rerun event", TimeSpan.FromSeconds(30));
            using (var counts = await RunAsync(forge, "list", new()))
                Assert.All(counts.RootElement.GetProperty("Subscriptions").EnumerateArray(), x => Assert.Equal(0, x.GetProperty("Failed").GetInt64()));
            await RunAsync(forge, "list", new() { Subscription = "events.unknown" }, success: false);
            await RunAsync(forge, "list", new(), connection, success: false);
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    // The listed job whose event deletes repository; the command shows no event content.
    private static async Task<Guid> JobOfAsync(ForgeTestFixture forge, IEnumerable<Guid> jobs, long repository)
    {
        var codec = EventCodec.For<RepositoryDeletionRequested>();
        foreach (var job in jobs)
        {
            await using var db = forge.Identity.SystemDb();
            var args = await db.Database.SqlQuery<byte[]>($"""SELECT args AS "Value" FROM work.jobs WHERE id = {job}""").SingleAsync(Ct);
            if (codec.Read(args, 1).RepositoryId == repository) return job;
        }
        throw new InvalidOperationException($"No listed job deletes repository {repository}.");
    }

    // While refused, removing repositories from client connection selections fails with an error that is not transient.
    private static async Task RefuseRemovalsAsync(ForgeTestFixture forge, bool refuse)
    {
        await using var admin = new NpgsqlConnection(forge.Identity.Database.ConnectionString);
        await admin.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(refuse ? """
            CREATE FUNCTION public.refuse_selection_removal() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'selection removal refused';
            END $$;
            CREATE TRIGGER refuse_selection_removal BEFORE DELETE ON oauth.client_connection_repositories
                FOR EACH STATEMENT EXECUTE FUNCTION public.refuse_selection_removal();
            """ : "DROP TRIGGER refuse_selection_removal ON oauth.client_connection_repositories", admin);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<JsonDocument> RunAsync(ForgeTestFixture forge, string action, FailedEventsQuery query, string? connection = null,
        bool success = true)
    {
        using var files = new EngineArtifactFixture(); var path = Path.Combine(files.Root, "query.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(query), Ct);
        var result = await TestProcess.RunAsync("dotnet", [typeof(FailedEventsCommand).Assembly.Location, "failed-events", action, "--configuration", path],
            new Dictionary<string, string> { ["CORFEDO_ConnectionStrings__Migration"] = connection ?? forge.Identity.Database.ConnectionString }, "",
            TimeSpan.FromSeconds(25));
        if (!success) { Assert.NotEqual(0, result.ExitCode); return JsonDocument.Parse("null"); }
        Assert.True(result.ExitCode == 0, result.Output);
        return JsonDocument.Parse(result.StandardOutput);
    }
}
