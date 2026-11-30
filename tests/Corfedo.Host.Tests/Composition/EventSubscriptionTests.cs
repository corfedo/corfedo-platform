using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Fleet;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Work;
using Corfedo.Features.Fleet.Composition;
using Corfedo.Features.Indexing.Composition;
using Corfedo.Intelligence.Composition;
using Corfedo.Intelligence.Dependencies.Projection;
using Npgsql;

namespace Corfedo.Host.Tests.Composition;

[Trait("Category", "Integration")]
public sealed class EventSubscriptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One process hosting Control and Worker runs the fleet and intelligence subscriptions. Each published event requests one job of every
    // subscription of its topic, and each job runs only its own subscription's handler, so a subscriber requests its work exactly once.
    [Fact]
    public async Task Events_reach_every_subscription_and_a_combined_host_runs_each_subscription_once()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var connection = await forge.Identity.Database.CreateRuntimeConnectionAsync();
        var repositoryId = await CatalogTestData.AddRepositoryAsync(forge.Identity, forge.Identity.Tenant, "events");
        await CountRequestsAsync(forge, deadlockFirst: false);
        using var host = await ControlAndWorkerAsync(connection, await forge.Identity.Database.CreateAuthenticationConnectionAsync());
        try
        {
            var tenant = forge.Identity.Tenant;
            await using (var publisher = forge.Identity.SystemDb())
            {
                await EventJobs.PublishAsync(host.Services, publisher, new IndexBuildAccepted { TenantId = tenant, RepositoryId = repositoryId, BuildId = Guid.NewGuid() }, Ct);
                await EventJobs.PublishAsync(host.Services, publisher, new RepositoryBuildPublished { TenantId = tenant, RepositoryId = repositoryId, BuildId = Guid.NewGuid() }, Ct);
            }

            // Two projection requests (accepted, published) merge into the repository's one outstanding job. Fleet's subscription to the
            // acceptance completes too, and the publish requested no job of any other subscription.
            await Eventual.UntilAsync(async () => await ProjectionsAsync(forge) == 1 && await EventsDrainedAsync(forge), "every subscription",
                TimeSpan.FromSeconds(30));
            Assert.Equal(new Dictionary<string, int>
            {
                [FleetSubscriptions.BuildAccepted.Key] = 1, [IntelligenceSubscriptions.BuildAccepted.Key] = 1, [IntelligenceSubscriptions.BuildPublished.Key] = 1
            }, await CompletedEventsAsync(forge));
            Assert.Equal((1, 2L), (await ProjectionsAsync(forge), await RequestCountAsync(forge)));
            // The events request no other work of the fixture's workspace. The periodic jobs are installation jobs; the security
            // overview's reconciliation requests the rebuild of a workspace without a read model, whatever the events.
            await using var db = forge.Identity.SystemDb();
            Assert.Empty(await db.Database.SqlQuery<string>($"""
                SELECT definition AS "Value" FROM work.jobs WHERE partition_key = {tenant.ToString("D")} AND definition NOT LIKE 'events.%'
                    AND definition NOT IN ({DependencyProjection.Definition.Key}, {SecurityOverviewReadModel.RebuildDefinition.Key})
                """).ToArrayAsync(Ct));
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    // A Gateway process subscribes identity to repository deletion: the event removes the repository from client connection selections.
    [Fact]
    public async Task A_gateway_removes_a_deleted_repository_from_client_connection_selections()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var connection = await forge.Identity.Database.CreateRuntimeConnectionAsync();
        var deleted = await CatalogTestData.AddRepositoryAsync(forge.Identity, external: "deleted");
        var kept = await CatalogTestData.AddRepositoryAsync(forge.Identity, external: "kept");
        var selected = await ClientConnectionSeed.ConnectionAsync(forge.Identity, forge.Identity.Actor, repositories: [deleted, kept]);
        await using var host = await AccessTestHost.BuildAsync(forge.Identity.Database, TestOperations.Gateway, connection: connection);
        await host.StartAsync(Ct);
        try
        {
            await using (var publisher = forge.Identity.SystemDb())
                await EventJobs.PublishAsync(host.Services, publisher, new RepositoryDeletionRequested
                    { TenantId = forge.Identity.Tenant, RepositoryId = deleted, FenceRevision = 2 }, Ct);
            await Eventual.UntilAsync(async () =>
            {
                await using var db = forge.Identity.TenantDb();
                return await db.ClientConnectionRepositories.Where(x => x.ClientConnectionId == selected.ConnectionId).Select(x => x.RepositoryId)
                    .ToArrayAsync(Ct) is [var only] && only == kept;
            }, "selection cleanup", TimeSpan.FromSeconds(30));
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    // A transient failure of a subscriber, here a deadlock reported by the database for its job request, retries the event job on the
    // subscription's backoff instead of failing it; the retry requests the work once.
    [Fact]
    public async Task A_transient_failure_of_a_subscriber_retries_the_event_instead_of_failing_it()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var connection = await forge.Identity.Database.CreateRuntimeConnectionAsync();
        var repositoryId = await CatalogTestData.AddRepositoryAsync(forge.Identity, forge.Identity.Tenant, "retried");
        await CountRequestsAsync(forge, deadlockFirst: true);
        using var host = await ControlAndWorkerAsync(connection, await forge.Identity.Database.CreateAuthenticationConnectionAsync());
        try
        {
            await using (var publisher = forge.Identity.SystemDb())
                await EventJobs.PublishAsync(host.Services, publisher, new RepositoryBuildPublished
                    { TenantId = forge.Identity.Tenant, RepositoryId = repositoryId, BuildId = Guid.NewGuid() }, Ct);

            await Eventual.UntilAsync(async () => await ProjectionsAsync(forge) == 1 && await EventsDrainedAsync(forge), "the retried event",
                TimeSpan.FromSeconds(30));
            Assert.Equal(new Dictionary<string, int> { [IntelligenceSubscriptions.BuildPublished.Key] = 1 }, await CompletedEventsAsync(forge));
            Assert.Equal(2L, await RequestCountAsync(forge));
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    // The Control and Worker owner hosts with the fleet and indexing subscriptions and the intelligence jobs, a slice within the combined profile.
    // Projection requests wait 30 seconds after the latest one, longer than the tests observe them, so the requested jobs stay scheduled.
    private static async Task<IHost> ControlAndWorkerAsync(string connection, string authentication)
    {
        var files = new ProfileFiles();
        IHost? host = null;
        try
        {
            host = ProfileHost.BuildSlice("combined", root => root.Requires<Corfedo.Host.Roles.ControlHost>().Requires<Corfedo.Host.Roles.WorkerHost>()
                .Requires<ControlFleetConsumer>().Requires<ControlIndexingConsumer>().Requires<IntelligenceJobs>(), ProfileHost.Configuration(files, OAuthWorld.Hosting, connection, authentication));
            host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(files.Dispose);
            await host.StartAsync(Ct);
            return host;
        }
        catch
        {
            host?.Dispose();
            files.Dispose();
            throw;
        }
    }

    // The scheduled projection jobs of the fixture's workspace.
    private static async Task<int> ProjectionsAsync(ForgeTestFixture forge) =>
        (await forge.Jobs.OutstandingAsync(DependencyProjection.Definition, Ct)).Count(x => !x.Running && x.Partition == forge.Identity.Tenant.ToString("D"));

    // Counts the projection requests that reach the job table, merged or not, in a sequence: a sequence is not transactional, so it also counts
    // the attempts that a raised error rolls back. With deadlockFirst the first request fails as a deadlock.
    private static async Task CountRequestsAsync(ForgeTestFixture forge, bool deadlockFirst)
    {
        await using var admin = new NpgsqlConnection(forge.Identity.Database.ConnectionString);
        await admin.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($$"""
            CREATE SEQUENCE public.projection_requests;
            CREATE FUNCTION public.count_projection_request() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            DECLARE attempt bigint;
            BEGIN
                IF NEW.definition = '{{DependencyProjection.Definition.Key}}' THEN
                    attempt := nextval('public.projection_requests');
                    IF attempt = 1 AND {{(deadlockFirst ? "true" : "false")}} THEN
                        RAISE EXCEPTION 'deadlock detected' USING ERRCODE = '40P01';
                    END IF;
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER count_projection_request BEFORE INSERT ON work.jobs FOR EACH ROW EXECUTE FUNCTION public.count_projection_request();
            """, admin);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long> RequestCountAsync(ForgeTestFixture forge)
    {
        await using var admin = new NpgsqlConnection(forge.Identity.Database.ConnectionString);
        await admin.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT last_value FROM public.projection_requests", admin);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    // No event job of the fixture's workspace is outstanding.
    private static async Task<bool> EventsDrainedAsync(ForgeTestFixture forge)
    {
        await using var db = forge.Identity.SystemDb();
        return await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM work.jobs
            WHERE definition LIKE 'events.%' AND partition_key = {forge.Identity.Tenant.ToString("D")} AND outcome IS NULL
            """).SingleAsync(Ct) == 0;
    }

    // The completed event jobs of the fixture's workspace by subscription.
    private static async Task<Dictionary<string, int>> CompletedEventsAsync(ForgeTestFixture forge)
    {
        await using var db = forge.Identity.SystemDb();
        return (await db.Database.SqlQuery<string>($"""
            SELECT definition AS "Value" FROM work.jobs WHERE definition LIKE 'events.%' AND partition_key = {forge.Identity.Tenant.ToString("D")}
                AND outcome = {(short)JobOutcome.Completed}
            """).ToArrayAsync(Ct)).CountBy(x => x).ToDictionary();
    }
}
