using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Execution;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Transport;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Corfedo.Testing.Hosting.EndToEnd;

public sealed class EngineSearchNodes
{
    private readonly EngineTestInputs _inputs;
    private readonly ContainerWorkspace _containers;
    private readonly EngineControlFixture _control;
    private readonly TestCertificates _certificates;
    private readonly Dictionary<string, IContainer> _nodes = [];

    internal EngineSearchNodes(EngineTestInputs inputs, ContainerWorkspace containers, EngineControlFixture control, TestCertificates certificates)
    { _inputs = inputs; _containers = containers; _control = control; _certificates = certificates; }

    public async Task StartAsync()
    {
        for (var index = 0; index < 2; index++)
        {
            var id = "fleet-" + index; var config = Path.Combine(_containers.Workspace, id); Directory.CreateDirectory(config);
            // A fixed host port keeps the advertised endpoint valid across node restarts.
            var port = FreePort();
            var endpoint = $"https://localhost:{port}";
            await EngineNodeFiles.WriteAsync(config, _certificates, "search", id, _control.RootCertificate);
            var controlEndpoint = new UriBuilder(_control.Address) { Host = _inputs.ContainerHost }.Uri;
            var variables = new Dictionary<string, string>(EngineNodeFiles.Variables("search", controlEndpoint))
            {
                ["CORFEDO_LISTEN"] = "0.0.0.0:8443", ["CORFEDO_ADVERTISED_ENDPOINT"] = endpoint,
                ["CORFEDO_GATEWAY_IDS"] = string.Join(',', EngineNodeFiles.Callers(PlatformRole.Gateway)),
                ["CORFEDO_LOADS"] = "2", ["CORFEDO_TRANSFER_BYTES"] = "268435456",
                ["CORFEDO_MAX_MEMORY_BYTES"] = "805306368", ["CORFEDO_MAX_DISK_BYTES"] = "1073741824", ["CORFEDO_MAX_ASSIGNMENTS"] = "4096",
                ["CORFEDO_COMPUTE_SLOTS"] = "2", ["CORFEDO_COMPUTE_QUEUE"] = "8", ["CORFEDO_EVICTION_GRACE_MS"] = "1000", ["CORFEDO_COMPACTION_MS"] = "1000"
            };
            var volume = await _containers.CreateVolumeAsync("search-" + index);
            _nodes[id] = await _containers.StartAsync("search-" + index, ContainerWorkspace.Container(_inputs.Image, 768L << 20, ContainerWorkspace.EngineUser)
                .WithPortBinding(port, 8443).WithEnvironment(variables)
                .WithBindMount(config, "/etc/corfedo", AccessMode.ReadOnly)
                .WithBindMount(_control.Artifacts.Root, "/artifacts", AccessMode.ReadOnly)
                .WithVolumeMount(volume, "/var/lib/corfedo").WithCommand("search"));
        }
    }

    /// <summary>Replaces the identity of stopped node <paramref name="id"/> with <paramref name="certificate"/>, which it loads when it starts.</summary>
    public void ReplaceIdentity(string id, X509Certificate2 certificate)
    {
        var config = Path.Combine(_containers.Workspace, id);
        TestCertificates.WritePem(certificate, Path.Combine(config, "identity.crt"), Path.Combine(config, "identity.key"));
        ContainerWorkspace.ShareReadOnly(config);
    }

    public async Task<int> StopAsync(string id) => (int)await ContainerWorkspace.StopAsync(_nodes[id]);

    public Task RestartAsync(string id) => _nodes[id].StartAsync();

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
