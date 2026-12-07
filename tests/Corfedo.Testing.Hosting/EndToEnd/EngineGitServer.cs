using System.Net;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Testing.Hosting.EndToEnd;

/// <summary>
/// Git repositories made from given files, each with one commit on <c>main</c>, served read-only over HTTPS with Git's dumb protocol
/// at <c>ORIGIN/NAME.git</c>. The origin names the container host, so engine containers clone from it, under a server certificate for
/// that host from an authority of the server's own (<see cref="Authority"/>). The dumb protocol fetches no single commit, so an indexer
/// clones through its fetch of the build's ref.
/// </summary>
public sealed class EngineGitServer : IAsyncDisposable
{
    // Git runs without the configuration of the user and the system, so no hook or signing setting of the machine applies.
    private static readonly Dictionary<string, string> GitEnvironment = new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null", ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_AUTHOR_NAME"] = "Corfedo Test", ["GIT_AUTHOR_EMAIL"] = "test@corfedo.test",
        ["GIT_COMMITTER_NAME"] = "Corfedo Test", ["GIT_COMMITTER_EMAIL"] = "test@corfedo.test"
    };
    private readonly TestCertificates _certificates;
    private readonly HttpsTestServer _server;

    private EngineGitServer(TestCertificates certificates, HttpsTestServer server, string origin, IReadOnlyDictionary<string, string> commits)
    { _certificates = certificates; _server = server; Origin = origin; Commits = commits; }

    public string Origin { get; }
    public X509Certificate2 Authority => _certificates.Root;
    /// <summary>The commit of each repository, by name.</summary>
    public IReadOnlyDictionary<string, string> Commits { get; }

    /// <summary>
    /// Writes the repositories (name, then path and content) under <paramref name="directory"/> and serves them at
    /// <c>https://HOST:PORT</c> on every interface.
    /// </summary>
    public static async Task<EngineGitServer> StartAsync(string host, string directory,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> repositories)
    {
        var served = Path.GetFullPath(Path.Combine(directory, "served"));
        var commits = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, files) in repositories)
        {
            var source = Path.Combine(directory, "source", name);
            foreach (var (path, content) in files)
            {
                var file = Path.Combine(source, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllTextAsync(file, content);
            }
            await GitAsync(source, "init", "--quiet", "--initial-branch=main");
            await GitAsync(source, "add", "--all");
            await GitAsync(source, "commit", "--quiet", "--message=Fixture content");
            commits[name] = (await GitAsync(source, "rev-parse", "HEAD")).Trim();
            var bare = Path.Combine(served, name + ".git");
            await GitAsync(directory, "clone", "--quiet", "--bare", source, bare);
            await GitAsync(bare, "update-server-info");
        }
        var certificates = new TestCertificates(serverDnsName: host);
        try
        {
            var server = await HttpsTestServer.StartAsync(certificates, null, _ => { }, app => app.Run(context => ServeAsync(context, served)),
                IPAddress.Any);
            return new(certificates, server, $"https://{host}:{server.Address.Port}", commits);
        }
        catch { certificates.Dispose(); throw; }
    }

    // A GET of a file under the served repositories; anything else is not found.
    private static async Task ServeAsync(HttpContext context, string root)
    {
        var file = Path.GetFullPath(Path.Combine(root, (context.Request.Path.Value ?? "").TrimStart('/')));
        if (!HttpMethods.IsGet(context.Request.Method) || !file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(file))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await context.Response.SendFileAsync(file);
    }

    private static async Task<string> GitAsync(string directory, params string[] arguments)
    {
        Directory.CreateDirectory(directory);
        var result = await TestProcess.RunAsync("git", ["-C", directory, .. arguments], GitEnvironment, "", TimeSpan.FromSeconds(30));
        if (result.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {result.Output}");
        return result.StandardOutput;
    }

    public async ValueTask DisposeAsync()
    {
        try { await _server.DisposeAsync(); }
        finally { _certificates.Dispose(); }
    }
}
