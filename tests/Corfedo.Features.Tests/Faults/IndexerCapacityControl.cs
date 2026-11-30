using Microsoft.Extensions.Hosting;
using Corfedo.Troupe.Testing;
using Corfedo.Testing.Processes;
using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Testing.Hosting.EndToEnd;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Faults;

internal sealed record CapacityControlInput
{
    public required string Root { get; init; }
    public string? ContainerHost { get; init; }
    public required string AuthenticationConnection { get; init; }
    public required ForgeProcessConfiguration Forge { get; init; }
    public required EngineArtifactSettings Storage { get; init; }
    public override string ToString() => "CapacityControlInput { [redacted] }";
}

internal static class IndexerCapacityControl
{
    internal static readonly string[] Nodes = ["dev-indexer", "dev-indexer-2"];
    internal static void ConfigureProbe(IHostApplicationBuilder builder, string root) => builder.TestServices(ProfileHost.Owner, services => services
        .AddSingleton(new CompetingClaims(root)).Configure<Grpc.AspNetCore.Server.GrpcServiceOptions>(options => options.Interceptors.Add<CompetingClaims>()));

    // The child exposes production authenticated endpoints against the same database and shared roots, with no validation consumer during the fault.
    public static async Task<int> RunAsync()
    {
        var input = JsonSerializer.Deserialize<CapacityControlInput>(await Console.In.ReadToEndAsync())!;
        var connection = Environment.GetEnvironmentVariable("CORFEDO_CRASH_TEST_POSTGRES")!;
        await using var server = await ControlProcess.StartAsync(connection, input.Storage, input.Forge, listener: true,
            authentication: input.AuthenticationConnection, containerHost: input.ContainerHost, configure: builder => ConfigureProbe(builder, input.Root));
        await WriteWorkerAsync(input.Root, "config-2", Nodes[1], server.Address, server.RootCertificate, input.ContainerHost);
        await File.WriteAllTextAsync(Path.Combine(input.Root, "child-ready"), "ready");
        await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(input.Root, "child-stop"))), "parent capacity probe completion", TimeSpan.FromMinutes(8));
        return 0;
    }

    /// <summary>
    /// Writes the identity files of worker <paramref name="node"/> into <paramref name="directory"/> of <paramref name="root"/> and its
    /// variables beside it, for the process that starts the container: Control at <paramref name="address"/> belongs to the writing process.
    /// </summary>
    internal static async Task WriteWorkerAsync(string root, string directory, string node, Uri address, string certificate, string? containerHost = null)
    {
        var config = Path.Combine(root, directory); Directory.CreateDirectory(config);
        await File.WriteAllTextAsync(Path.Combine(config, "ca.crt"), await File.ReadAllTextAsync(containerHost is null ? "/etc/ssl/certs/ca-certificates.crt" : Path.Combine(root, "system-roots.crt")) + "\n" + certificate);
        using (var certificates = new Corfedo.Testing.Transport.TestCertificates())
            await EngineNodeFiles.WriteAsync(config, certificates, "indexer", node, certificate);
        var endpoint = containerHost is null ? address : new UriBuilder(address) { Host = containerHost }.Uri;
        await File.WriteAllLinesAsync(VariablesFile(root, directory), EngineNodeFiles.IndexerVariables(endpoint, maxPendingResults: 8).Select(x => x.Key + "=" + x.Value));
    }

    /// <summary>The variables <see cref="WriteWorkerAsync"/> wrote for the worker of <paramref name="directory"/>.</summary>
    internal static async Task<Dictionary<string, string>> ReadWorkerVariablesAsync(string root, string directory) =>
        (await File.ReadAllLinesAsync(VariablesFile(root, directory))).Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);

    private static string VariablesFile(string root, string directory) => Path.Combine(root, directory + ".env");

    private sealed class CompetingClaims(string root) : Interceptor
    {
        private int _refusals;
        public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
        {
            if (request is not ClaimBuildsRequest claim) return await continuation(request, context);
            await File.WriteAllTextAsync(Path.Combine(root, "claim-arrived-" + claim.Node.NodeId), "claim arrived", context.CancellationToken);
            await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(root, "claims-open"))), "competing initial claim barrier", TimeSpan.FromSeconds(35));
            var response = await continuation(request, context);
            if (response is ClaimBuildsResponse { Assignments.Count: 0 } && File.Exists(Path.Combine(root, "receipt-recorded")) && Interlocked.Increment(ref _refusals) >= 2)
                await File.WriteAllTextAsync(Path.Combine(root, "refused-twice-" + claim.Node.NodeId), "production capacity refusal", context.CancellationToken);
            return response;
        }
    }
}
