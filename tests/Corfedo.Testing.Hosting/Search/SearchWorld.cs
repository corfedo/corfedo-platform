using Corfedo.Testing.Postgres;
using Corfedo.Testing.Transport;
using System.Collections.Concurrent;
using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Changes;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Testing.Hosting.Search;

public static class SearchWorld
{
    public sealed class QueryState
    {
        public ConcurrentQueue<SearchRequest> Requests { get; } = new();
        public Func<SearchRequest, ServerCallContext, Task<SearchResponse>>? OnCall { get; set; }
        public ConcurrentQueue<ModuleStatisticsRequest> StatisticsRequests { get; } = new();
        public Func<ModuleStatisticsRequest, ServerCallContext, Task<ModuleStatisticsResponse>>? OnStatistics { get; set; }
        public ConcurrentQueue<RankModulesRequest> RankRequests { get; } = new();
        public Func<RankModulesRequest, ServerCallContext, Task<RankModulesResponse>>? OnRank { get; set; }
        public ConcurrentQueue<TallyRequest> TallyRequests { get; } = new();
        public Func<TallyRequest, ServerCallContext, Task<TallyResponse>>? OnTally { get; set; }
        public ConcurrentQueue<SymbolLookupRequest> LookupRequests { get; } = new();
        public Func<SymbolLookupRequest, ServerCallContext, Task<SymbolLookupResponse>>? OnLookup { get; set; }
        public ConcurrentQueue<FindUsagesRequest> UsageRequests { get; } = new();
        public Func<FindUsagesRequest, ServerCallContext, Task<FindUsagesResponse>>? OnFindUsages { get; set; }
        public ConcurrentQueue<HydrateRequest> HydrateRequests { get; } = new();
        public Func<HydrateRequest, ServerCallContext, Task<HydrateResponse>>? OnHydrate { get; set; }
        public ConcurrentQueue<ListTreeRequest> TreeRequests { get; } = new();
        public Func<ListTreeRequest, ServerCallContext, Task<ListTreeResponse>>? OnListTree { get; set; }
        public ConcurrentQueue<ListSymbolsRequest> SymbolRequests { get; } = new();
        public Func<ListSymbolsRequest, ServerCallContext, Task<ListSymbolsResponse>>? OnListSymbols { get; set; }
        public ConcurrentQueue<ReadFileRequest> FileRequests { get; } = new();
        public Func<ReadFileRequest, ServerCallContext, Task<ReadFileResponse>>? OnReadFile { get; set; }
        public ConcurrentQueue<ReadChunksRequest> ChunkRequests { get; } = new();
        public Func<ReadChunksRequest, ServerCallContext, Task<ReadChunksResponse>>? OnReadChunks { get; set; }
    }
    // This service, behind mutual TLS, is a controlled transport fault fixture, not a Rust search implementation or engine qualification.
    public sealed class QueryEndpoint(QueryState state) : EngineQuery.EngineQueryBase
    {
        public override Task<SymbolLookupResponse> LookupSymbols(SymbolLookupRequest request, ServerCallContext context)
        {
            state.LookupRequests.Enqueue(request.Clone());
            return state.OnLookup?.Invoke(request, context) ?? Task.FromResult(new SymbolLookupResponse { Page = new()
                { Totals = new(), Execution = new() { WorkUnits = 10 } } });
        }
        public override Task<FindUsagesResponse> FindUsages(FindUsagesRequest request, ServerCallContext context)
        {
            state.UsageRequests.Enqueue(request.Clone());
            return state.OnFindUsages?.Invoke(request, context) ?? Task.FromResult(new FindUsagesResponse { Page = new() { Execution = new() { WorkUnits = 10 } } });
        }
        public override Task<HydrateResponse> Hydrate(HydrateRequest request, ServerCallContext context)
        {
            state.HydrateRequests.Enqueue(request.Clone());
            return state.OnHydrate?.Invoke(request, context) ?? Task.FromResult(new HydrateResponse { Execution = new() });
        }
        // Without a handler a tally is one complete step without files.
        public override Task<TallyResponse> Tally(TallyRequest request, ServerCallContext context)
        {
            state.TallyRequests.Enqueue(request.Clone());
            return state.OnTally?.Invoke(request, context) ?? Task.FromResult(new TallyResponse { Step = new() { Execution = new() { WorkUnits = 10 } } });
        }
        // Without a handler a node's statistics part has no terms and a terms digest of the SHA-256 width.
        public override Task<ModuleStatisticsResponse> ModuleStatistics(ModuleStatisticsRequest request, ServerCallContext context)
        {
            state.StatisticsRequests.Enqueue(request.Clone());
            return state.OnStatistics?.Invoke(request, context) ?? Task.FromResult(new ModuleStatisticsResponse { Statistics = new()
            {
                Statistics = new() { Revision = 1, TermsDigest = ByteString.CopyFrom(new byte[32]), FieldTokens = { 0, 0, 0, 0 } },
                Execution = new() { WorkUnits = 10 }
            } });
        }
        // Without a handler a node ranks no module.
        public override Task<RankModulesResponse> RankModules(RankModulesRequest request, ServerCallContext context)
        {
            state.RankRequests.Enqueue(request.Clone());
            return state.OnRank?.Invoke(request, context) ?? Task.FromResult(new RankModulesResponse { Candidates = new() { Execution = new() { WorkUnits = 10 } } });
        }
        public override Task<SearchResponse> Search(SearchRequest request, ServerCallContext context)
        {
            state.Requests.Enqueue(request.Clone());
            // Without a handler a node uses a supplied ranking and states it, as a node of the module ranking rounds does.
            return state.OnCall?.Invoke(request, context) ?? Task.FromResult(new SearchResponse { Page = new()
            { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10 },
                ModuleRanking = request.ModuleRanking is null ? ModuleRankingSource.Node : ModuleRankingSource.Supplied } });
        }
    }
    // Controlled authenticated content responses exercise Gateway fences and transport; real Rust artifacts have a separate qualification gate.
    public sealed class ContentEndpoint(QueryState state) : EngineContent.EngineContentBase
    {
        public override Task<ReadChunksResponse> ReadChunks(ReadChunksRequest request, ServerCallContext context)
        {
            state.ChunkRequests.Enqueue(request.Clone());
            return state.OnReadChunks?.Invoke(request, context) ?? Task.FromResult(new ReadChunksResponse { Status = ReadStatus.Unavailable, Execution = new() });
        }
        public override Task<ListTreeResponse> ListTree(ListTreeRequest request, ServerCallContext context)
        {
            state.TreeRequests.Enqueue(request.Clone());
            return state.OnListTree?.Invoke(request, context) ?? Task.FromResult(new ListTreeResponse { Status = ReadStatus.Unavailable, Execution = new() });
        }
        public override Task<ListSymbolsResponse> ListSymbols(ListSymbolsRequest request, ServerCallContext context)
        {
            state.SymbolRequests.Enqueue(request.Clone());
            return state.OnListSymbols?.Invoke(request, context) ?? Task.FromResult(new ListSymbolsResponse { Status = ReadStatus.Unavailable, Execution = new() });
        }
        public override Task<ReadFileResponse> ReadFile(ReadFileRequest request, ServerCallContext context)
        {
            state.FileRequests.Enqueue(request.Clone());
            return state.OnReadFile?.Invoke(request, context) ?? Task.FromResult(new ReadFileResponse { File = request.File.Clone(), Status = ReadStatus.Unavailable });
        }
    }
    public sealed class CallFixture : IAsyncDisposable
    {
        private readonly TestCertificates _certificates = new();
        private readonly string _directory = Directory.CreateTempSubdirectory("corfedo-search-call-").FullName;
        private HttpsTestServer? _firstServer;
        private HttpsTestServer? _secondServer;
        public QueryState First { get; } = new();
        public QueryState Second { get; } = new();
        public DatabaseCommandCapture Commands { get; } = new();
        public ServingFixture Serving { get; private set; } = null!;
        public RegisterNodeRequest FirstNode { get; private set; } = null!;
        public RegisterNodeRequest SecondNode { get; private set; } = null!;
        public IReadOnlyList<RegisterNodeRequest> Nodes => [FirstNode, SecondNode];
        public EngineConnections Pool { get; private set; } = null!;
        public ReplicaSelector Selector { get; } = new();
        public SearchGroupCall Call { get; private set; } = null!;
        public InvocationAuthority Authority => Serving.Forge.Identity.Authority;
        public Task<PreparedCodeRead> PrepareAsync() => Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead
            { RepositoryIds = [Serving.RepositoryId] }).AsTask();
        public Task<string> RepositoryNameAsync() => Serving.RepositoryNameAsync();
        /// <summary>
        /// Two engine search nodes serving one published build to the Gateway of a <see cref="ServingFixture"/>. <paramref name="configuration"/>
        /// adds or changes the Gateway's settings values and <paramref name="overrides"/> replaces its externals. With
        /// <paramref name="rankingRounds"/> both nodes serve the module ranking rounds.
        /// </summary>
        public static async Task<CallFixture> CreateAsync(Action<IServiceCollection, Corfedo.Runtime.Execution.HostedOwners> register,
            IReadOnlyDictionary<string, string?>? configuration = null, Action<Microsoft.Extensions.Hosting.IHostApplicationBuilder>? overrides = null, TimeProvider? time = null,
            Func<Corfedo.Engine.Protocol.V1.BuildAssignment, EngineArtifactFixture, Task<ArtifactReference[]>>? shardProducer = null, bool observeSessions = false,
            bool rankingRounds = false)
        {
            var f = new CallFixture();
            try
            {
                f._firstServer = await f.Start("call-a", f.First); f._secondServer = await f.Start("call-b", f.Second);
                var values = new Dictionary<string, string?>(configuration ?? new Dictionary<string, string?>());
                f.Serving = await ServingFixture.CreateAsync(register, gatewayInterceptor: f.Commands, time: time, gatewayConfiguration: values,
                    gatewayOverrides: overrides, observeSessions: observeSessions);
                await using (var db = f.Serving.Forge.Identity.SystemDb())
                { var policy = await db.ServingPolicies.SingleAsync(); policy.ReplicaCount = 2; policy.Revision++; await db.SaveAuthorityAsync(); }
                var firstNode = f.FirstNode = await f.Register("call-a", f._firstServer.Address, rankingRounds);
                f.SecondNode = await f.Register("call-b", f._secondServer.Address, rankingRounds);
                var build = await f.Serving.AcceptAsync(shardProducer: shardProducer); await f.Serving.ReconcileAsync(build);
                foreach (var node in new[] { firstNode, f.SecondNode }) await f.Serving.ReportAsync(ServingFixture.Ready(await f.Serving.SnapshotAsync(node)));
                Assert.True(await f.Serving.PublishAsync(build));
                foreach (var node in new[] { firstNode, f.SecondNode }) await f.Serving.ReportAsync(ServingFixture.Ready(await f.Serving.SnapshotAsync(node)));
                f.Pool = new(f.Serving.Forge.GatewayServices.GetRequiredService<WorkloadCredentials>(), TimeProvider.System, new());
                f.Call = new(new EngineSearchCall(f.Pool), f.Selector, f.Serving.Forge.GatewayReads);
                await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
                    (await f.PrepareAsync()).Repositories.Single().Replicas.Count == 2, "Gateway publication feed");
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }
        public async Task ReadyAsync()
        {
            foreach (var node in Nodes) await Serving.ReportAsync(ServingFixture.Ready(await Serving.SnapshotAsync(node)));
        }
        // Publish a replacement beside the serving build on both nodes; the original complete copies remain retained under canonical Control authority.
        public async Task PublishReplacementAsync()
        {
            var nextBuild = await Serving.AcceptAsync(); Assert.True(await Serving.ReconcileAsync(nextBuild));
            await ReadyAsync();
            Assert.True(await Serving.PublishAsync(nextBuild));
            await ReadyAsync();
            await Serving.Forge.WaitForReadStateAsync();
        }
        // Discovers a second forge repository without building it; returns its repository ID.
        public async Task<long> DiscoverOtherRepositoryAsync()
        {
            var forge = Serving.Forge;
            forge.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)], HasMore = false };
            forge.BuildRepositories["43"] = ForgeTestFixture.Repository(43);
            await using var db = forge.Identity.TenantDb();
            var rule = await db.DiscoveryRules.SingleAsync();
            await forge.DiscoverAsync(rule.ForgeConnectionId, rule.RuleId);
            return (await db.Repositories.SingleAsync(x => x.ExternalRepositoryId == "43")).RepositoryId;
        }
        // Discovers a second forge repository and publishes its build on both nodes beside the first; returns its repository ID.
        public async Task<long> PublishOtherRepositoryAsync()
        {
            var forge = Serving.Forge;
            var repository = await DiscoverOtherRepositoryAsync();
            var build = await Serving.AcceptAsync(repository); Assert.True(await ReconcileAsync(build)); await ReadyAsync();
            Assert.True(await PublishAsync(build)); await ReadyAsync();
            await forge.WaitForReadStateAsync();
            return repository;
        }
        // Publishes a second repository and leaves each repository ready on one node only, so a search runs as two groups; returns the
        // second repository's ID.
        public async Task<long> TwoGroupsAsync()
        {
            var other = await PublishOtherRepositoryAsync();
            var read = await Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead());
            var artifacts = read.Repositories.ToDictionary(x => x.RepositoryId, x => x.Shards.Select(s => s.ArtifactId).ToHashSet());
            foreach (var (node, lost) in new[] { (FirstNode, other), (SecondNode, Serving.RepositoryId) })
            {
                var report = ServingFixture.Ready(await Serving.SnapshotAsync(node));
                foreach (var artifact in report.Artifacts)
                    if (artifacts[lost].Contains(EngineGuid.FromBytes(artifact.ArtifactId))) artifact.State = PlacementState.Failed;
                await Serving.ReportAsync(report);
            }
            await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
                (await Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead())).Repositories.All(x => x.Replicas.Count == 1), "one node for each repository");
            return other;
        }
        public Task<bool> ReconcileAsync(Corfedo.Testing.Hosting.Fleet.FleetRepository build) => Serving.ReconcileAsync(build);
        public Task<bool> PublishAsync(Corfedo.Testing.Hosting.Fleet.FleetRepository build) => Serving.PublishAsync(build);
        public const string HeldBuildText = "held build\n";
        // Holds the first engine file read of one build until released. Files of that build read HeldBuildText; other builds'
        // files keep the default content.
        public (TaskCompletionSource Entered, TaskCompletionSource Release) HoldFirstRead(Guid build)
        {
            var held = (Entered: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Release: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            foreach (var state in new[] { First, Second })
                state.OnReadFile = async (request, _) =>
                {
                    if (EngineGuid.FromBytes(request.File.Build.Build.BuildId) != build) return EngineReadResponses.Found(request);
                    if (held.Entered.TrySetResult()) await held.Release.Task;
                    return EngineReadResponses.Found(request, HeldBuildText);
                };
            return held;
        }
        public async Task<DateTimeOffset> DatabaseNowAsync()
        {
            await using var db = Serving.Forge.Identity.TenantDb();
            return await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
        }
        // Moves the retention end of the fixture repository's replaced build and waits until the Gateway applies it.
        public async Task RetainUntilAsync(DateTimeOffset retainUntil)
        {
            await using (var db = Serving.Forge.Identity.TenantDb())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await db.RepositoryPublications.Where(x => x.RepositoryId == Serving.RepositoryId)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, retainUntil));
                (await db.TenantRoutingStates.SingleAsync()).Revision++;
                await db.SaveAuthorityAsync(); await transaction.CommitAsync();
            }
            await Serving.Forge.WaitForReadStateAsync();
        }
        // Adds active tenant administrators and announces the access change, as membership writers do.
        public async Task<Guid[]> AddAdministratorsAsync(int count)
        {
            var identity = Serving.Forge.Identity;
            var actors = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            await using (var db = identity.SystemDb())
            {
                foreach (var actor in actors)
                {
                    db.Actors.Add(new() { ActorId = actor });
                    db.Memberships.Add(new() { TenantId = identity.Tenant, ActorId = actor, Role = Corfedo.Data.Entities.Identity.MembershipRole.Administrator });
                }
                await db.SaveChangesAsync();
            }
            await using (var db = identity.TenantDb())
            {
                var access = await db.TenantAccessStates.SingleAsync(); access.Revision++;
                ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantAccess, identity.Tenant, (string?)null, access.Revision);
                await db.SaveChangesAsync();
            }
            return actors;
        }
        // Found answers for every lookup and content read on both nodes.
        public void AnswerReads()
        {
            foreach (var state in new[] { First, Second })
            {
                state.OnReadFile = (request, _) => Task.FromResult(EngineReadResponses.Found(request));
                state.OnListTree = (request, _) => Task.FromResult(TreePage(request));
                state.OnListSymbols = (request, _) => Task.FromResult(SymbolPage(request));
                state.OnReadChunks = (_, _) => Task.FromResult(new ReadChunksResponse { Status = ReadStatus.Found, Execution = new() { WorkUnits = 10 },
                    Chunks = { new SourceChunk { Range = new() { Start = 0, End = 7 }, StartLine = 1, EndLine = 1, Content = "needle\n",
                        Highlights = { new ByteRange { Start = 0, End = 6 } } } } });
                state.OnLookup = (request, _) => Task.FromResult(new SymbolLookupResponse { Page = new()
                {
                    Totals = new() { Declarations = 1, Repositories = { new RepositoryDeclarations { RepositoryId = request.Builds.RepositoryIds[0], Declarations = 1 } },
                        Languages = { new LanguageDeclarations { Language = "csharp", Declarations = 1 } } },
                    Execution = new() { WorkUnits = 10 },
                    Hits = { new SymbolLookupHit { Order = EngineOrderKeys.Declaration(10, new() { RepositoryId = request.Builds.RepositoryIds[0], FileOrdinal = 7 }, 2),
                        Target = new() { File = new() { RepositoryId = request.Builds.RepositoryIds[0], FileOrdinal = 7 },
                        Range = new() { Start = 3, End = 8 }, SymbolOrdinal = 2 } } }
                } });
                state.OnHydrate = (request, _) => Task.FromResult(new HydrateResponse
                {
                    Execution = new() { WorkUnits = 20, RetainedResults = (ulong)request.Targets.Count },
                    Matches = { request.Targets.Select(target => new HydratedMatch { Status = ReadStatus.Found, Target = target.Clone(), Path = "src/Example.cs",
                        Symbol = new() { Ordinal = target.SymbolOrdinal, Name = "Example", Kind = SymbolKind.Class, Range = target.Range.Clone(), StartLine = 1, EndLine = 2 } }) }
                });
            }
        }
        private Task<HttpsTestServer> Start(string nodeId, QueryState state) => TestSearchNodes.StartAsync(_certificates, nodeId,
            builder => builder.Services.AddSingleton(state),
            app => { app.MapGrpcService<QueryEndpoint>(); app.MapGrpcService<ContentEndpoint>(); });
        private async Task<RegisterNodeRequest> Register(string id, Uri address, bool rankingRounds)
        {
            var node = EngineControlFixture.Registration(NodeRole.Search); node.Node.NodeId = id; node.AdvertisedEndpoint = address.AbsoluteUri.TrimEnd('/');
            if (rankingRounds) node.SupportedProtocolVersions.Add(EngineCompatibility.RankingRoundsProtocolVersion);
            node.Search.MaxDiskBytes = node.Search.ManagedMemoryBytes = 1024 * 1024 * 1024;
            Assert.Equal(LifecycleDecision.Accepted, (await Serving.Control.Client.RegisterNodeAsync(node, Serving.Control.Headers(id, NodeRole.Search))).Decision);
            return node;
        }
        public async ValueTask DisposeAsync()
        {
            Pool?.Dispose();
            if (Serving is not null) await Serving.DisposeAsync();
            if (_firstServer is not null) await _firstServer.DisposeAsync();
            if (_secondServer is not null) await _secondServer.DisposeAsync();
            _certificates.Dispose(); Directory.Delete(_directory, true);
        }
    }
    public static async Task<CallFixture> FixtureAsync(Action<IServiceCollection, Corfedo.Runtime.Execution.HostedOwners> register, ReadEvents captured, ReadExecutionOptions? limits = null, GatewayReadCompletedOptions? readEvents = null, Action<Microsoft.Extensions.Hosting.IHostApplicationBuilder>? overrides = null, TimeProvider? time = null,
        bool rankingRounds = false)
    {
        var values = new Dictionary<string, string?>();
        foreach (var (key, value) in limits is null ? [] : ProfileHost.Values(limits)) values[key] = value;
        foreach (var (key, value) in readEvents is null ? [] : ProfileHost.Values(readEvents)) values[key] = value;
        var f = await CallFixture.CreateAsync(register, values, builder =>
        {
            // The process's recorder stays registered. Only the search flow publishes to the captured queue, so its later batch SQL is measured separately.
            Corfedo.Troupe.Testing.TestOverrides.ReplaceForTest<SearchFlow>(builder, ProfileHost.Owner,
                ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<SearchFlow>(provider, captured.Events(provider))));
            overrides?.Invoke(builder);
        }, time: time, rankingRounds: rankingRounds);
        f.First.OnCall = f.Second.OnCall = (request, _) => Task.FromResult(Page(request)); return f;
    }
    public static async Task WarmAsync(CallFixture f)
    {
        var read = await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead());
        var pool = f.Serving.Forge.GatewayServices.GetRequiredService<EngineConnections>();
        foreach (var node in read.Repositories.SelectMany(x => x.Replicas).Select(x => x.Node).Distinct())
            using (pool.Get(node)) { }
    }
    public static ReadContinuation Decode(CallFixture f, string token) =>
        new GatewayContinuationTokens(f.Serving.Forge.Encryption, Corfedo.Testing.Execution.ActorOperation.Context(f.Authority)).Validate(token, f.Serving.Forge.GatewayServices.GetRequiredService<ChangeFeedClock>().DatabaseNow);
    public static string Expire(CallFixture f, string token, InvocationAuthority? caller = null)
    {
        var tokens = new GatewayContinuationTokens(f.Serving.Forge.Encryption, Corfedo.Testing.Execution.ActorOperation.Context(caller ?? f.Authority));
        var now = f.Serving.Forge.GatewayServices.GetRequiredService<ChangeFeedClock>().DatabaseNow;
        var value = tokens.Validate(token, now);
        return tokens.Create(value with { IssuedAt = now.AddMinutes(-2), ExpiresAt = now.AddMinutes(-1) });
    }
    public static void AssertWarm(CallFixture f)
    {
        Assert.Empty(f.Commands.Commands);
        Assert.Equal(0, f.Commands.TransactionStarts); Assert.Equal(0, f.Commands.TransactionCommits); Assert.Equal(0, f.Commands.TransactionRollbacks);
    }
    public static SearchResponse Page(SearchRequest request)
    {
        var rank = request.After.IsEmpty ? 3 : 2;
        var result = request.Options.ResultType == SearchResultType.Repository
            ? new SearchResult { Repository = new() { RepositoryId = request.Builds.RepositoryIds[0],
                Order = EngineOrderKeys.Repositories(request.Builds.RepositoryIds[0]) } }
            : FileResult(request, rank);
        // File pages end at their result, so they continue; a repository page is the last.
        return new() { Page = new() { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10 }, Results = { result },
            Next = request.Options.ResultType == SearchResultType.Repository ? ByteString.Empty : OrderKey(result) } };
    }
    private static ByteString OrderKey(SearchResult result) => result.File?.Order ?? result.Repository.Order;
    // Controlled cursor bytes exercise opaque transport only; the fixture does not implement Rust's cursor formats.
    public static ListTreeResponse TreePage(ListTreeRequest request)
    {
        var result = new ListTreeResponse { Status = ReadStatus.Found, Execution = new() { WorkUnits = 10 } };
        // Entry paths are relative to the repository root; the root's entries have no directory prefix.
        var prefix = request.Directory.Length == 0 ? "" : request.Directory + "/";
        if (request.HasContinuation) result.Entries.Add(new TreeEntry { Path = prefix + "zz.cs", SizeBytes = 9 });
        else
        {
            result.Entries.Add(new TreeEntry { Path = prefix + "module", Directory = true });
            result.Entries.Add(new TreeEntry { Path = prefix + "z.cs", SizeBytes = 10 });
            result.Continuation = ByteString.CopyFromUtf8("next");
        }
        return result;
    }
    public static ListSymbolsResponse SymbolPage(ListSymbolsRequest request)
    {
        var start = request.HasContinuation ? (uint)request.Continuation[0] : 0u;
        return new() { Status = ReadStatus.Found, Execution = new() { WorkUnits = 10 }, Continuation = ByteString.CopyFrom([(byte)(start + 2)]),
            Symbols = { new SymbolRecord { Ordinal = start, Name = "Class", Kind = SymbolKind.Class, Range = new() { Start = 0, End = 10 }, StartLine = 1, EndLine = 3 },
                new SymbolRecord { Ordinal = start + 1, Name = "Method", Kind = SymbolKind.Method, Range = new() { Start = 3, End = 8 }, ParentOrdinal = start, StartLine = 2, EndLine = 2 } } };
    }
    public static SearchResult FileResult(SearchRequest request, int rank)
    {
        var position = new FilePosition { RepositoryId = request.Builds.RepositoryIds[0], FileOrdinal = (uint)(3 - rank) };
        return new() { File = FileHit(request, rank, position) };
    }
    private static FileSearchResult FileHit(SearchRequest request, int rank, FilePosition position) => new()
    {
        FileLength = 12,
        File = new() { Build = request.Builds.Pins()[0], Path = "src/code.cs" },
        Position = position, Order = EngineOrderKeys.File(request.Options.ResultType, rank, position),
        ContentMatch = request.Options.ResultType == SearchResultType.FileMatch
            ? new() { Ranges = { new ByteRange { Start = (ulong)rank, End = (ulong)rank + 1 } } } : null
    };
}
