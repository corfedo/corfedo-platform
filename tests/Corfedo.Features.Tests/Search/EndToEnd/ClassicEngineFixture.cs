using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Testing.Processes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using Corfedo.Contracts.Repositories;

namespace Corfedo.Features.Tests.Search.EndToEnd;

/// <summary>Real Rust shard encoding and RPC execution behind authenticated fixture TLS endpoints.</summary>
internal sealed class ClassicEngineFixture : IAsyncDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("corfedo-classic-engine-").FullName;
    private readonly string _executable;
    private string _corpus;
    private Process? _process;
    private Task<string>? _stdout, _stderr;
    private GrpcChannel? _channel;
    public CallFixture Calls { get; private set; } = null!;
    public Dictionary<int, long> Repositories { get; } = [];
    public Dictionary<long, string> Names { get; } = [];
    public string BinarySha256 => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(_executable)));
    public string CorpusSha256 => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(_corpus)));
    private ClassicEngineFixture(string executable, string corpus) { _executable = executable; _corpus = corpus; }

    // Indexes the engine's canonical corpus, or the given files: repositories 1 and 2 with at least two files, 3 and 4 with at most one.
    public static async Task<ClassicEngineFixture> CreateAsync(IReadOnlyList<(int Repository, string Path, string Content)>? corpus = null)
    {
        static string Required(string name) => Path.GetFullPath(Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException($"Explicit canonical search test requires {name}."));
        var fixture = new ClassicEngineFixture(Required("CORFEDO_TEST_CLASSIC_ENGINE"), corpus is null ? Required("CORFEDO_TEST_CLASSIC_CORPUS") : "");
        try
        {
            if (corpus is not null)
            {
                fixture._corpus = Path.Combine(fixture._directory, "corpus.json");
                await File.WriteAllTextAsync(fixture._corpus, JsonSerializer.Serialize(corpus.Select(x => new { repository = x.Repository, path = x.Path, content = x.Content })));
            }
            fixture.Calls = await CallFixture.CreateAsync(TestOperations.Register,
                shardProducer: (assignment, files) => fixture.ShardsAsync(1, assignment, files));
            var forge = fixture.Calls.Serving.Forge;
            fixture.Repositories[1] = fixture.Calls.Serving.RepositoryId;
            forge.Pages[1] = new() { HasMore = false, Repositories = Enumerable.Range(42, 4).Select(id => ForgeTestFixture.Repository(id)).ToArray() };
            foreach (var repository in forge.Pages[1].Repositories) forge.BuildRepositories[repository.ExternalRepositoryId.ToString()] = repository;
            var rule = await forge.CreateRuleAsync();
            await forge.DiscoverAsync(rule);
            // The repository listing reads the Gateway's authorization snapshot, which sees discovered repositories once the change feed delivers them.
            await forge.WaitForFeedAsync();
            var catalogue = await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority);
            foreach (var repository in catalogue.Repositories) fixture.Names[repository.RepositoryId] = repository.Name;
            for (var number = 2; number <= 4; number++)
            {
                var id = catalogue.Repositories.Single(r => r.Name.EndsWith("/corfedo/repo" + (41 + number), StringComparison.Ordinal)).RepositoryId;
                fixture.Repositories[number] = id;
                var build = await fixture.Calls.Serving.AcceptAsync(id,
                    shardProducer: (assignment, files) => fixture.ShardsAsync(number, assignment, files));
                Assert.True(await fixture.Calls.Serving.ReconcileAsync(build));
                await fixture.ReadyAsync();
                Assert.True(await fixture.Calls.Serving.PublishAsync(build));
                await fixture.ReadyAsync();
            }
            await forge.WaitForReadStateAsync();
            await fixture.StartAsync();
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }
    private async Task<ArtifactReference[]> ShardsAsync(int number, Corfedo.Engine.Protocol.V1.BuildAssignment assignment, EngineArtifactFixture files)
    {
        var input = Path.Combine(_directory, $"assignment-{number}.pb");
        var output = Path.Combine(_directory, $"shards-{number}.pb");
        await File.WriteAllBytesAsync(input, assignment.ToByteArray());
        var result = await TestProcess.RunAsync(_executable,
            ["build", input, _corpus, number.ToString(), files.Root, output],
            new Dictionary<string, string>(), "", TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, result.Output);
        var shards = AssignmentSnapshot.Parser.ParseFrom(await File.ReadAllBytesAsync(output));
        return shards.Search.Select(x => x.Artifact).ToArray();
    }
    private async Task ReadyAsync()
    {
        await using var db = Calls.Serving.Forge.Identity.SystemDb();
        var nodes = await db.EngineNodes.Where(n => n.NodeId == "call-a" || n.NodeId == "call-b").ToArrayAsync();
        Assert.Equal(2, nodes.Length);
        foreach (var replica in nodes)
        {
            var node = new RegisterNodeRequest { Node = new() { NodeId = replica.NodeId,
                Incarnation = Corfedo.Features.Engine.EngineGuid.ToBytes(replica.Incarnation) } };
            await Calls.Serving.ReportAsync(ServingFixture.Ready(await Calls.Serving.SnapshotAsync(node)));
        }
    }
    private async Task StartAsync()
    {
        var snapshot = Path.Combine(_directory, "snapshot.pb"); var ready = Path.Combine(_directory, "ready.json");
        var assignments = await Calls.Serving.SnapshotAsync(Calls.SecondNode);
        Assert.Equal(6, assignments.Search.Count);
        await File.WriteAllBytesAsync(snapshot, assignments.ToByteArray());
        var start = new ProcessStartInfo(_executable) { UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "serve", Calls.Serving.Control.Artifacts.Root, snapshot, ready }) start.ArgumentList.Add(argument);
        _process = Process.Start(start) ?? throw new InvalidOperationException("Rust fixture failed to start.");
        _stdout = _process.StandardOutput.ReadToEndAsync(); _stderr = _process.StandardError.ReadToEndAsync();
        await Eventual.UntilAsync(async () =>
        {
            if (_process.HasExited) throw new InvalidOperationException(await _stderr);
            return File.Exists(ready);
        }, "real canonical Rust node readiness", TimeSpan.FromSeconds(45));
        // The node's listener accepts the Gateway identity the fixture names and refuses a connection without a client certificate.
        using var metadata = JsonDocument.Parse(await File.ReadAllTextAsync(ready));
        string Value(string name) => metadata.RootElement.GetProperty(name).GetString()!;
        var root = X509CertificateLoader.LoadCertificateFromFile(Value("ca"));
        var endpoint = Value("endpoint");
        _channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { HttpHandler = Handler(root, X509Certificate2.CreateFromPemFile(Value("certificate"), Value("key"))) });
        var client = new EngineQuery.EngineQueryClient(_channel);
        Calls.First.OnCall = Calls.Second.OnCall = async (request, context) =>
            await client.SearchAsync(request, deadline: context.Deadline, cancellationToken: context.CancellationToken);
        Calls.First.OnLookup = Calls.Second.OnLookup = async (request, context) =>
            await client.LookupSymbolsAsync(request, deadline: context.Deadline, cancellationToken: context.CancellationToken);
        Calls.First.OnHydrate = Calls.Second.OnHydrate = async (request, context) =>
            await client.HydrateAsync(request, deadline: context.Deadline, cancellationToken: context.CancellationToken);
        using var anonymous = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { HttpHandler = Handler(root, null) });
        var refused = await Assert.ThrowsAsync<RpcException>(() => new EngineQuery.EngineQueryClient(anonymous).SearchAsync(new SearchRequest()).ResponseAsync);
        Assert.NotEqual(StatusCode.OK, refused.StatusCode);
    }

    private static SocketsHttpHandler Handler(X509Certificate2 root, X509Certificate2? certificate)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, server, _, errors) => Corfedo.Testing.Transport.TestCertificates.Trusts(root, server, errors);
        if (certificate is not null) handler.SslOptions.ClientCertificates = [certificate];
        return handler;
    }
    public async ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        if (_process is not null)
        {
            _process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await _process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(); }
            if (_stdout is not null) await _stdout;
            if (_stderr is not null) await _stderr;
            _process.Dispose();
        }
        if (Calls is not null) await Calls.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }
}
