using System.Text.Json;
using Corfedo.Testing.Containers;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Corfedo.Testing.Hosting.EndToEnd;

public sealed class EngineIndexerFixture : IAsyncDisposable
{
    private readonly EngineTestInputs _inputs;
    private readonly bool _ownsContainers;
    private EngineIndexerFixture(EngineTestInputs inputs, ContainerWorkspace? containers)
    { _inputs = inputs; _ownsContainers = containers is null; Containers = containers ?? new(inputs.WorkspaceRoot); }
    public ContainerWorkspace Containers { get; }
    public string Workspace => Containers.Workspace;
    public EngineControlFixture Control { get; private set; } = null!;
    public IContainer Worker { get; private set; } = null!;
    public string RuntimeDirectory => Path.Combine(Workspace, "runtime");
    public const string RepositoryCommit = "7fa5b0fe4a18c9b981b21290c3ca9320b2d6415b";

    /// <summary>
    /// Starts Control for the engine worker over <paramref name="forge"/>'s database and forge. <paramref name="configure"/> adds test-owned
    /// services; Control runs the indexing loops unless <paramref name="recovery"/> is false, and the fleet loops when <paramref name="fleet"/>.
    /// </summary>
    public static async Task<EngineIndexerFixture> CreateAsync(EngineTestInputs inputs, ForgeTestFixture forge,
        IInterceptor? interceptor = null, Action<IHostApplicationBuilder>? configure = null,
        bool fleet = false, ContainerWorkspace? containers = null, bool recovery = true)
    {
        var fixture = new EngineIndexerFixture(inputs, containers);
        try
        {
            fixture.Control = await EngineControlFixture.CreateAsync(interceptor: interceptor, identity: forge.Identity, configure: builder =>
            {
                forge.ConfigureControl(builder);
                configure?.Invoke(builder);
            }, runtime: forge.ControlRuntime, observed: forge.ControlObserved, artifactRoot: Path.Combine(fixture.Workspace, "artifacts"),
                time: TimeProvider.System, fleet: fleet, containerHost: inputs.ContainerHost, recovery: recovery, files: forge.ControlFiles);
            await File.WriteAllTextAsync(Path.Combine(fixture.Workspace, "inputs.json"), JsonSerializer.Serialize(inputs));
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }

    public async Task StartWorkerAsync(bool observableRuntime = false)
    {
        var config = Path.Combine(Workspace, "config");
        var roots = await Containers.ReadImageFileAsync(_inputs.Image, "/etc/ssl/certs/ca-certificates.crt");
        // Git reaches the forge through the image's roots and the test CA; Control's connection trusts only the test CA.
        await File.WriteAllTextAsync(Path.Combine(config, "ca.crt"), roots + "\n" + Control.RootCertificate);
        using (var certificates = new Corfedo.Testing.Transport.TestCertificates())
            await EngineNodeFiles.WriteAsync(config, certificates, "indexer", "dev-indexer", Control.RootCertificate);
        var endpoint = new UriBuilder(Control.Address) { Host = _inputs.ContainerHost }.Uri;
        var container = ContainerWorkspace.Container(_inputs.Image, 2048L << 20)
            .WithEnvironment("GIT_SSL_CAINFO", "/etc/corfedo/ca.crt")
            .WithEnvironment(EngineNodeFiles.IndexerVariables(endpoint, maxPendingResults: 100))
            .WithBindMount(config, "/etc/corfedo", AccessMode.ReadOnly)
            .WithBindMount(Control.Artifacts.Root, "/artifacts")
            .WithCommand("indexer");
        if (observableRuntime)
        {
            // Faults observe the real durable outbox through a bind that survives worker restarts.
            Directory.CreateDirectory(RuntimeDirectory);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(RuntimeDirectory, (UnixFileMode)511);
            container = container.WithBindMount(RuntimeDirectory, "/var/lib/corfedo");
        }
        else container = container.WithVolumeMount(await Containers.CreateVolumeAsync("runtime"), "/var/lib/corfedo");
        Worker = await Containers.StartAsync("worker", container);
    }

    public async Task<int> StopWorkerAsync() => (int)await ContainerWorkspace.StopAsync(Worker);

    public async Task KillWorkerAndRemoveRuntimeAsync()
    {
        await ContainerWorkspace.KillAsync(Worker);
        var remove = await Containers.StartAsync("remove-runtime", ContainerWorkspace.Container(_inputs.Image, 64L << 20, user: "10001:10001")
            .WithBindMount(RuntimeDirectory, "/runtime").WithEntrypoint("rm").WithCommand("-rf", "/runtime/indexer"));
        if (await remove.GetExitCodeAsync() != 0) throw new InvalidOperationException("Removing the worker runtime directory failed.");
    }

    public async Task<int> WorkerExitCodeAsync() => (int)await Worker.GetExitCodeAsync();

    public async ValueTask DisposeAsync()
    {
        try { if (_ownsContainers) await Containers.DisposeAsync(); }
        finally
        {
            try { if (Control is not null) await Control.DisposeAsync(); }
            finally { if (Directory.Exists(RuntimeDirectory)) Directory.Delete(RuntimeDirectory, recursive: true); }
        }
    }
}
