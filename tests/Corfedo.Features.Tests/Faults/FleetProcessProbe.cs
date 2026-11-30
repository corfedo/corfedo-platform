using System.Security.Cryptography.X509Certificates;
using Corfedo.Features.Fleet.Publication;
using Corfedo.Testing.Processes;
using Corfedo.Troupe.Testing;
using System.Diagnostics;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Work;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence.Composition;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Faults;

internal sealed record FleetProcessInput
{
    public required string Mode { get; init; }
    public required string Root { get; init; }
    public string Boundary { get; init; } = "place";
    public required EngineArtifactSettings Storage { get; init; }
    public required ForgeProcessConfiguration Forge { get; init; }
    public required string AuthenticationConnection { get; init; }
}

/// <summary>The probe's engine listener, its CA and a certificate of that CA for the search node <c>dev-search</c>.</summary>
internal sealed record FleetProcessEndpoint
{
    public required string Address { get; init; }
    public required string Certificate { get; init; }
    public required string NodeCertificate { get; init; }
    public required string NodeKey { get; init; }
}

/// <summary>Separate Control process using production handlers, the engine listener and optional fleet loops.</summary>
internal static class FleetProcessProbe
{
    public static async Task<int> RunAsync()
    {
        var connection = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_POSTGRES")!;
        var input = JsonSerializer.Deserialize<FleetProcessInput>(await Console.In.ReadToEndAsync())!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        var ct = deadline.Token;
        var hosted = input.Mode is "host" or "crash";
        await using var server = await ControlProcess.StartAsync(connection, input.Storage, input.Forge,
            input.Mode == "crash" ? [new KillAfterSave(input)] : null, listener: true, fleet: hosted, authentication: input.AuthenticationConnection,
            policy: EngineControlFixture.FastFleet, configure: builder =>
            {
                builder.TestServices(ProfileHost.Owner, services => services
                    .AddSingleton(new FleetFailureTrace(input.Root)).Configure<Grpc.AspNetCore.Server.GrpcServiceOptions>(options => options.Interceptors.Add<FleetFailureTrace>()));
                // Corfedo Work's store reaches the database as the product context does, so a partition cuts the probe's leases with its steps.
                builder.ReplaceForTest<Npgsql.NpgsqlDataSource>(ProfileHost.Owner, ServiceDescriptor.KeyedSingleton(DurableWork.Schema, (_, _) =>
                    Npgsql.NpgsqlDataSource.Create(new Npgsql.NpgsqlConnectionStringBuilder(connection) { ApplicationName = "corfedo-work" }.ConnectionString)),
                    DurableWork.Schema);
            });
        // The test CA is per process, so the parent calls as the search node with a certificate of this process's CA.
        using (var certificates = new Corfedo.Testing.Transport.TestCertificates())
        using (var node = certificates.IssueEngine("search", "dev-search"))
        using (var key = node.GetECDsaPrivateKey()!)
            await File.WriteAllTextAsync(Path.Combine(input.Root, "endpoint.json"), JsonSerializer.Serialize(new FleetProcessEndpoint
            { Address = server.Address.AbsoluteUri, Certificate = server.RootCertificate, NodeCertificate = node.ExportCertificatePem(),
                NodeKey = key.ExportPkcs8PrivateKeyPem() }), ct);
        if (hosted)
        {
            await WaitAsync(input, "stop", TimeSpan.FromSeconds(70));
            return 0;
        }
        var destination = server.Services.GetRequiredService<OperationInvoker>();
        var leases = server.Services.GetRequiredService<LeaseOperations>();
        var reconcile = server.Services.GetRequiredService<ReconcileOperations>();
        // The fixture's fleet policy: the claimed lease expires five seconds after the claim unless renewed.
        var sources = new FleetSources(EngineControlFixture.FastFleet);
        var lease = Assert.Single(await leases.ClaimDueAsync(sources.Repositories.Leases, 1, ct)).Lease;
        var repository = await destination.InvokeSystemAsync(new StartRepositoryReconciliation { TenantId = lease.Key.TenantId, RepositoryId = lease.Key.RepositoryId,
            Hold = FleetHold.Of(lease, leases, reconcile) }, ct);
        Task<RenewResult> renew() => leases.RenewAsync(lease, ct).AsTask();
        await File.WriteAllTextAsync(Path.Combine(input.Root, "claim.json"), JsonSerializer.Serialize(new { lease.Epoch }), ct);
        async Task<bool> PlaceAsync() => await destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = repository }, ct);
        async Task CompleteAsync(bool failed) =>
            await destination.InvokeSystemAsync(new CompleteRepositoryReconciliation { Run = repository, Failed = failed }, ct);
        if (input.Mode == "recover")
        {
            Assert.True(await PlaceAsync()); await CompleteAsync(false);
            return 0;
        }
        if (input.Mode == "partition")
        {
            await WaitAsync(input, "cut", TimeSpan.FromSeconds(20));
            await Assert.ThrowsAnyAsync<Npgsql.NpgsqlException>(renew);
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(PlaceAsync)).Code);
            await File.WriteAllTextAsync(Path.Combine(input.Root, "refused"), "database authority unavailable", ct);
        }
        await WaitAsync(input, "resume", TimeSpan.FromSeconds(60));
        Assert.False((await renew()).Valid);
        await RefusedAsync(PlaceAsync); await Assert.ThrowsAsync<LeaseLostException>(() => CompleteAsync(true));
        await RefusedAsync(async () => await destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = repository }, ct));
        return 0;
    }

    // A step of a run whose lease was taken over commits nothing: it stops before its guarded write, or its guard finds the lease lost.
    private static async Task RefusedAsync(Func<Task<bool>> step)
    {
        try { Assert.False(await step()); }
        catch (LeaseLostException) { }
    }

    private static Task WaitAsync(FleetProcessInput input, string name, TimeSpan timeout) => Eventual.UntilAsync(
        () => Task.FromResult(File.Exists(Path.Combine(input.Root, name))), $"fleet process barrier {name}", timeout);

    private sealed class FleetFailureTrace(string root) : Interceptor
    {
        public override async Task ServerStreamingServerHandler<TRequest, TResponse>(TRequest request, IServerStreamWriter<TResponse> response,
            ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation)
        {
            try { await continuation(request, response, context); }
            catch (Exception error)
            {
                // Record only exception types, never request bodies, database credentials or provider messages.
                var types = new List<string>();
                for (Exception? current = error; current is not null; current = current.InnerException) types.Add(current.GetType().FullName!);
                await File.WriteAllTextAsync(Path.Combine(root, "transport-failure.txt"), string.Join(" -> ", types));
                throw;
            }
        }
    }

    private sealed class KillAfterSave(FleetProcessInput input) : SaveChangesInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken cancellationToken = default)
        {
            if (data.Context is not CorfedoDbContext db) return result;
            var matches = input.Boundary == "publish"
                ? db.AuditEvents.Local.Any(a => a.Action == "serving.build.published")
                : db.DesiredPlacements.Local.Any(p => p.Kind == IndexArtifactKind.Shard);
            if (!matches) return result;
            // The bounded fault holds saved SQL before commit. SIGKILL prevents all graceful cleanup and releases locks only through process loss.
            await File.WriteAllTextAsync(Path.Combine(input.Root, "saved"), "uncommitted SQL reached");
            await WaitAsync(input, "kill", TimeSpan.FromSeconds(20));
            Process.GetCurrentProcess().Kill();
            throw new InvalidOperationException("The killed Control process cannot return from its mutation.");
        }
    }
}
