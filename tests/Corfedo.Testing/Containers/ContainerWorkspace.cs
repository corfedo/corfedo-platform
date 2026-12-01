using System.Runtime.InteropServices;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Volumes;

namespace Corfedo.Testing.Containers;

/// <summary>
/// The Testcontainers containers and volumes of one test, with a host workspace that the Docker host can bind-mount.
/// Disposal saves every container's output into the workspace and removes the containers and volumes; the
/// Testcontainers resource reaper removes them when the test process dies first.
/// </summary>
public sealed class ContainerWorkspace : IAsyncDisposable
{
    private readonly string _prefix = "corfedo-test-" + Guid.NewGuid().ToString("N")[..12];
    private readonly List<(string Name, IContainer Container)> _containers = [];
    private readonly List<IVolume> _volumes = [];
    public string Workspace { get; }

    public ContainerWorkspace(string workspaceRoot)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Container tests require a Linux or macOS Docker host workspace.");
        Workspace = Path.Combine(Path.GetFullPath(workspaceRoot), _prefix);
        foreach (var path in new[] { Workspace, Path.Combine(Workspace, "config"), Path.Combine(Workspace, "artifacts") })
        {
            Directory.CreateDirectory(path);
            ShareWritable(path);
        }
    }

    // Containers run as other users than the test, so what the test shares with them gets explicit modes; the host's umask
    // does not decide what a container can read or write.
    private const UnixFileMode ReadableFile = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode ReadableDirectory = ReadableFile | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
    private const UnixFileMode WritableDirectory = ReadableDirectory | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    /// <summary>
    /// Makes a file the test wrote readable by every container user, or a directory together with everything under it. The only
    /// place tests set file modes; nothing on Windows, where no container test runs.
    /// </summary>
    public static void ShareReadOnly(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        if (!Directory.Exists(path)) { File.SetUnixFileMode(path, ReadableFile); return; }
        File.SetUnixFileMode(path, ReadableDirectory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
            File.SetUnixFileMode(entry, Directory.Exists(entry) ? ReadableDirectory : ReadableFile);
    }

    /// <summary>Makes a directory writable by every container user.</summary>
    public static void ShareWritable(string directory)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, WritableDirectory);
    }

    /// <summary>
    /// The engine image's user with the test user's group on Linux, where bind-mounted files keep their host owner: it reads
    /// owner-and-group files (0640) of the workspace without making them readable to other users. Docker Desktop and Colima
    /// map bind-mount ownership to the container user, so the image's own user applies there.
    /// </summary>
    public static string? EngineUser => OperatingSystem.IsLinux() ? $"10001:{getgid()}" : null;

    /// <summary>
    /// The test process's user and group on Linux, where bind-mounted files keep their host owner. A container that writes into the
    /// test's directories runs as it, as Control and the engine share one user in a deployment, so the test can move and delete
    /// what the container wrote. Docker Desktop and Colima map bind-mount ownership, so the image's own user applies there.
    /// </summary>
    public static string? TestUser => OperatingSystem.IsLinux() ? $"{getuid()}:{getgid()}" : null;

    /// <summary>
    /// A container of one CPU and the given memory that `docker stop` gives 25 seconds to exit gracefully. It reaches the
    /// test host as `host.docker.internal` on any Docker host.
    /// </summary>
    public static ContainerBuilder Container(string image, long memoryBytes, string? user = null) => new ContainerBuilder(image)
        .WithExtraHost("host.docker.internal", "host-gateway")
        .WithCreateParameterModifier(parameters =>
        {
            if (user is not null) parameters.User = user;
            parameters.HostConfig ??= new();
            parameters.HostConfig.NanoCPUs = 1_000_000_000;
            parameters.HostConfig.Memory = memoryBytes;
            parameters.StopTimeout = TimeSpan.FromSeconds(25);
            // Published ports are reachable from the test host only.
            foreach (var bindings in parameters.HostConfig.PortBindings?.Values ?? [])
                foreach (var binding in bindings) binding.HostIP = "127.0.0.1";
        });

    public async Task<IContainer> StartAsync(string label, ContainerBuilder builder)
    {
        var name = _prefix + "-" + label;
        var container = builder.WithName(name).Build();
        _containers.Add((name, container));
        await container.StartAsync();
        return container;
    }

    public async Task<IVolume> CreateVolumeAsync(string label)
    {
        var volume = new VolumeBuilder().WithName(_prefix + "-" + label).Build();
        _volumes.Add(volume);
        await volume.CreateAsync();
        return volume;
    }

    /// <summary>Reads a file of the image through a short-lived container that writes it to its output.</summary>
    public async Task<string> ReadImageFileAsync(string image, string path)
    {
        var reader = await StartAsync("read-" + Guid.NewGuid().ToString("N")[..8],
            Container(image, 64L << 20).WithEntrypoint("cat").WithCommand(path));
        if (await reader.GetExitCodeAsync() != 0) throw new InvalidOperationException($"Reading {path} from {image} failed.");
        return (await reader.GetLogsAsync(timestampsEnabled: false)).Stdout;
    }

    /// <summary>Stops the container gracefully and returns its exit code.</summary>
    public static async Task<long> StopAsync(IContainer container)
    {
        await container.StopAsync();
        return await container.GetExitCodeAsync();
    }

    /// <summary>Sends SIGKILL, so the process gets no chance to shut down.</summary>
    public static async Task KillAsync(IContainer container)
    {
        using var client = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(ResourceReaper.DefaultSessionId).Build();
        await client.Containers.KillContainerAsync(container.Id, new ContainerKillParameters { Signal = "KILL" });
        await container.GetExitCodeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        List<Exception> failures = [];
        foreach (var (name, container) in _containers.AsEnumerable().Reverse())
        {
            try
            {
                var (stdout, stderr) = await container.GetLogsAsync(timestampsEnabled: false);
                await File.WriteAllTextAsync(Path.Combine(Workspace, name + ".log"), stdout + stderr);
            }
            catch (Exception error) { failures.Add(error); }
            try { await container.DisposeAsync(); }
            catch (Exception error) { failures.Add(error); }
        }
        foreach (var volume in _volumes.AsEnumerable().Reverse())
        {
            try { await volume.DisposeAsync(); }
            catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count != 0) throw new AggregateException("Container test cleanup failed. Workspace: " + Workspace, failures);
    }

    [DllImport("libc")]
    private static extern uint getuid();

    [DllImport("libc")]
    private static extern uint getgid();
}
