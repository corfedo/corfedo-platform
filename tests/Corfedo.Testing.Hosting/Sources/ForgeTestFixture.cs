using Corfedo.Data.Entities.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Transport;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Sources.Sync;
using Corfedo.Features.Sources.Forge;
using Corfedo.Testing.Execution;
using Corfedo.Work;
using Corfedo.Runtime.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Troupe.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;
using ForgeAdaptersComponent = Corfedo.Features.Sources.Forge.Composition.ForgeAdapters;

namespace Corfedo.Testing.Hosting.Sources;

public sealed class ForgeTestFixture : IAsyncDisposable
{
    public string ForgeOrigin { get; private init; } = "https://forge.example";
    public IdentityFixture Identity { get; private set; } = null!;
    private readonly byte[] _encryptionKey = RandomNumberGenerator.GetBytes(32);
    public SecretEncryption Encryption { get; }
    private ForgeTestFixture() => Encryption = new("forge-test", new Dictionary<string, byte[]> { ["forge-test"] = _encryptionKey });
    // A child Control process uses the same disposable encryption authority and verified fixture HTTPS origin.
    public ForgeProcessConfiguration ProcessConfiguration => new() {
        ApiOrigin = new Uri(_provider!.Address, "/api/v3/").AbsoluteUri, RootCertificate = _certificates.Root.ExportCertificatePem(),
        EncryptionKey = Convert.ToBase64String(_encryptionKey) };
    private readonly RSA _key = TestKeys.CreateRsa();
    private readonly TestCertificates _certificates = new();
    private HttpsTestServer? _provider;
    private AccessTransport? _transport;
    private IHost? _worker;
    /// <summary>Corfedo Work over the fixture's database, for the jobs that tests run directly and the jobs their code requests.</summary>
    public TestJobs Jobs { get; private set; } = null!;
    private int _providerCalls;
    /// <summary>The runtime credential of the fixture's processes, whose product sessions are pooled as a deployment's are.</summary>
    public string RuntimeConnectionString { get; private set; } = "";
    private ForgeSessionObservation? _observation;
    /// <summary>The Gateway's product sessions, observed physically; only a fixture created with <c>observeSessions</c> has them.</summary>
    public ForgeSessionObservation Observation => _observation
        ?? throw new InvalidOperationException("The fixture observes product sessions only when created with observeSessions: true.");
    /// <summary>The runtime credential for a Control beside this fixture, unless the fixture observes sessions (<see cref="ControlObserved"/>).</summary>
    public string? ControlRuntime => _observation is null ? RuntimeConnectionString : null;
    /// <summary>The observed connection for a Control beside an observing fixture, whose product sessions the probe counts with the Gateway's.</summary>
    public string? ControlObserved => _observation?.ConnectionString;
    public int ProviderCalls => _providerCalls;
    public int ProviderStatus { get; set; } = 201;
    public Func<Task>? DuringProviderCall { get; set; }
    public Func<Task>? DuringPageCall { get; set; }
    public Func<Task>? DuringRevisionCall { get; set; }
    /// <summary>Answers a provider request before the default routes, such as a repository by name or a token request; false leaves it to them.</summary>
    public Func<HttpContext, Task<bool>>? RespondAsync { get; set; }
    public string Commit { get; set; } = new('a', 40);
    /// <summary>Repositories, by external ID, that the forge no longer finds: REST reads by ID answer 404 and GraphQL nodes are not found.</summary>
    public HashSet<long> Gone { get; } = [];
    /// <summary>The repository has no commits: GitHub answers its revision calls with 409 Conflict.</summary>
    public bool EmptyRepository { get; set; }
    public GitHubRepository BuildRepository { get; set; } = Repository(42);
    public Dictionary<string, GitHubRepository> BuildRepositories { get; } = [];
    public string? ResolvedSelector { get; private set; }
    public System.Collections.Concurrent.ConcurrentBag<string> OwnerListings { get; } = [];
    public Dictionary<int, GitHubRepositoryPage> Pages { get; } = new()
    {
        [1] = new() { Repositories = [Repository(42)], HasMore = false }
    };
    // A GitHub resolution query: alias r<n> is the repository whose global ID is i<n>, at the fixture's commit.
    private string GraphQLAnswer(JsonElement variables)
    {
        var data = new Dictionary<string, object?>(); var errors = new List<object>();
        foreach (var variable in variables.EnumerateObject().Where(x => x.Name[0] == 'i'))
        {
            var item = BuildRepositories.Values.Append(BuildRepository).FirstOrDefault(x => x.GlobalId == variable.Value.GetString());
            if (item is not null && Gone.Contains(item.ExternalRepositoryId)) item = null;
            if (item is null) errors.Add(new { type = "NOT_FOUND", path = new[] { "r" + variable.Name[1..] }, message = "Could not resolve to a node." });
            data["r" + variable.Name[1..]] = item is null ? null : new
            {
                id = item.GlobalId, databaseId = item.ExternalRepositoryId, nameWithOwner = item.FullName, url = item.CloneUrl[..^4], isArchived = item.Archived,
                isDisabled = item.Disabled, isFork = item.Fork, visibility = Visibility(item.Visibility).ToUpperInvariant(), isEmpty = EmptyRepository,
                @object = EmptyRepository ? null : new { oid = Commit }
            };
        }
        return errors.Count == 0 ? JsonSerializer.Serialize(new { data }) : JsonSerializer.Serialize(new { data, errors });
    }
    private static string Visibility(RepositoryVisibility value) => value == RepositoryVisibility.Public ? "public" : "private";
    public static GitHubRepository Repository(long id, string? name = null, bool archived = false, bool disabled = false, bool fork = false,
        RepositoryVisibility visibility = RepositoryVisibility.Private)
    {
        name ??= "corfedo/repo" + id;
        return new() { ExternalRepositoryId = id, GlobalId = "R_" + id.ToString(System.Globalization.CultureInfo.InvariantCulture), FullName = name, CloneUrl = "https://forge.example/" + name + ".git", Archived = archived, Disabled = disabled,
            Fork = fork, Visibility = visibility };
    }
    public async Task<DiscoveryRuleSnapshot> CreateRuleAsync(bool remote = false, string? owner = null, bool includeArchived = false)
    {
        var connection = (await Gateway(remote).InvokeAsync(Input(), Identity.Authority)).Connection;
        return (await Gateway(remote).InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = connection.ForgeConnectionId,
            Name = "Discovery", Owner = owner, IncludeArchived = includeArchived }, Identity.Authority)).Rule;
    }
    public IGateway Gateway(bool remote, InvocationChannel channel = InvocationChannel.Browser) => _transport!.Catalog(remote, channel);
    public IGateway Search(bool remote, InvocationChannel channel = InvocationChannel.Browser) => _transport!.Search(remote, channel);
    public IServiceProvider GatewayServices => _transport!.Services;
    private readonly System.Collections.Concurrent.ConcurrentBag<Corfedo.Testing.Execution.ActorOperation> _reads = [];
    public IServiceProvider ReadServices(InvocationAuthority? authority = null)
    {
        var operation = new Corfedo.Testing.Execution.ActorOperation(GatewayServices, authority ?? Identity.Authority);
        _reads.Add(operation);
        return operation.Services;
    }
    public Corfedo.Features.Search.Reads.CodeReads GatewayReads => ReadServices().GetRequiredService<Corfedo.Features.Search.Reads.CodeReads>();
    public Corfedo.Runtime.Execution.OperationInvoker GatewayDestination => _transport!.Destination;
    /// <summary>The Gateway's process, reached on its internal listener with the workload certificates of its profile files.</summary>
    public AccessTransport GatewayTransport => _transport!;
    /// <summary>The invoker of the Worker's operations, which synchronization slices run through.</summary>
    public Corfedo.Runtime.Execution.OperationInvoker WorkerDestination => _worker!.Services.GetRequiredService<Corfedo.Runtime.Execution.OperationInvoker>();
    public SaveForgeConnectionRequest Input() => new() { Provider = SourceProvider.GitHub, CredentialKind = SourceCredentialKind.GitHubApp,
        Name = " Forge ", ForgeOrigin = ForgeOrigin, Credential = Credential() };
    public GitHubAppCredentialInput Credential(long installationId = 99) =>
        new() { AppId = 123, InstallationId = installationId, PrivateKeyPem = _key.ExportPkcs8PrivateKeyPem() };
    /// <summary>
    /// The Gateway profile reached through <see cref="AccessTransport"/>, with the fixture's forge provider, forge client and secret key; the
    /// Worker's operations, which synchronization invokes, run in a component slice of their own (<see cref="WorkerOperations"/>).
    /// <paramref name="configuration"/> adds or changes the settings values of both; <paramref name="overrides"/> replaces further externals of the
    /// Gateway and <paramref name="workerOverrides"/> those of the Worker's operations. <paramref name="observeSessions"/> opens the product
    /// sessions unpooled and counts them (<see cref="Observation"/>), for tests of the sessions an operation holds.
    /// </summary>
    public static async Task<ForgeTestFixture> CreateAsync(Action<IServiceCollection, Corfedo.Runtime.Execution.HostedOwners> register, IInterceptor? fault = null,
        Action<IHostApplicationBuilder>? overrides = null, string origin = "https://forge.example", TimeProvider? time = null,
        IReadOnlyDictionary<string, string?>? configuration = null, Action<IHostApplicationBuilder>? workerOverrides = null, bool observeSessions = false)
    {
        var fixture = new ForgeTestFixture { ForgeOrigin = origin };
        try
        {
            fixture.Identity = await AccessTestData.AdministratorAsync();
            fixture.Jobs = await TestJobs.StartAsync(fixture.Identity.Database.ConnectionString, RequestedJobs);
            var runtime = fixture.RuntimeConnectionString = await fixture.Identity.Database.CreateRuntimeConnectionAsync();
            if (observeSessions)
                fixture._observation = new(new ProductConnectionProbe(runtime, fixture.Identity.Database.ConnectionString, () => DatabaseCommandCapture.RequestActive));
            if (fault is DatabaseCommandCapture capture) capture.ScopeToRequests();
            fixture._provider = await HttpsTestServer.StartAsync(fixture._certificates, null, _ => { }, app => app.Run(async context =>
            {
                Interlocked.Increment(ref fixture._providerCalls);
                if (fixture._observation is { } observation)
                    observation.ConnectionsDuringProviderCall.Add(await observation.Probe.OpenConnectionsAsync(context.RequestAborted));
                if (fixture.DuringProviderCall is { } action) await action();
                if (fixture.RespondAsync is { } respond && await respond(context)) return;
                if (context.Request.Method == "GET")
                {
                    if (context.Request.Path.Value!.Contains("/commits/", StringComparison.Ordinal))
                    {
                        fixture.ResolvedSelector = context.Request.Path.Value.Split("/commits/", StringSplitOptions.None)[1];
                        if (fixture.DuringRevisionCall is { } revisionAction) await revisionAction();
                        if (fixture.EmptyRepository) { context.Response.StatusCode = 409; await context.Response.WriteAsync("""{"message":"Git Repository is empty."}"""); return; }
                        await context.Response.WriteAsync(fixture.Commit); return;
                    }
                    if (context.Request.Path.Value.Contains("/repositories/", StringComparison.Ordinal))
                    {
                        var repositoryId = context.Request.Path.Value.Split('/')[^1];
                        var item = fixture.BuildRepositories.GetValueOrDefault(repositoryId, fixture.BuildRepository);
                        if (fixture.Gone.Contains(item.ExternalRepositoryId))
                        { context.Response.StatusCode = 404; await context.Response.WriteAsync("""{"message":"Not Found"}"""); return; }
                        await context.Response.WriteAsJsonAsync(new { id = item.ExternalRepositoryId, node_id = item.GlobalId, full_name = item.FullName,
                            clone_url = item.CloneUrl, archived = item.Archived, disabled = item.Disabled,
                            fork = item.Fork, visibility = Visibility(item.Visibility) }); return;
                    }
                    if (fixture.DuringPageCall is { } pageAction) await pageAction();
                    var number = int.Parse(context.Request.Query["page"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
                    var page = fixture.Pages[number];
                    // Owner listings (organization or user) answer with an array and a next link; they list the same pages.
                    if (context.Request.Path.Value.Contains("/orgs/", StringComparison.Ordinal) || context.Request.Path.Value.Contains("/users/", StringComparison.Ordinal))
                    {
                        fixture.OwnerListings.Add(context.Request.Path.Value);
                        if (page.HasMore) context.Response.Headers.Link = "<https://forge.example/next>; rel=\"next\"";
                        await context.Response.WriteAsJsonAsync(page.Repositories.Select(x => new { id = x.ExternalRepositoryId, node_id = x.GlobalId, full_name = x.FullName,
                            clone_url = x.CloneUrl, archived = x.Archived, disabled = x.Disabled, fork = x.Fork, visibility = Visibility(x.Visibility) }));
                        return;
                    }
                    await context.Response.WriteAsJsonAsync(new { total_count = page.HasMore ? number * 100 + 1 : (number - 1) * 100 + page.Repositories.Count,
                        repositories = page.Repositories.Select(x => new { id = x.ExternalRepositoryId, node_id = x.GlobalId, full_name = x.FullName, clone_url = x.CloneUrl,
                            archived = x.Archived, disabled = x.Disabled, fork = x.Fork, visibility = Visibility(x.Visibility) }) });
                    return;
                }
                using var body = await JsonDocument.ParseAsync(context.Request.Body);
                if (context.Request.Path.Value!.EndsWith("/graphql", StringComparison.Ordinal))
                {
                    if (fixture.DuringRevisionCall is { } revisionAction) await revisionAction();
                    await context.Response.WriteAsync(fixture.GraphQLAnswer(body.RootElement.GetProperty("variables")));
                    return;
                }
                context.Response.StatusCode = fixture.ProviderStatus;
                if (body.RootElement.TryGetProperty("repository_ids", out var ids))
                    await context.Response.WriteAsJsonAsync(new { token = "ghs_scoped", expires_at = DateTimeOffset.UtcNow.AddHours(1),
                        permissions = new { contents = "read", metadata = "read" }, repositories = ids.EnumerateArray().Select(x => new { id = x.GetInt64() }) });
                else await context.Response.WriteAsJsonAsync(new { token = "ghs_metadata", expires_at = DateTimeOffset.UtcNow.AddHours(1), permissions = new { metadata = "read" } });
            }));
            var origins = new ForgeOrigins((_, _) => new Uri(fixture._provider.Address, "/api/v3/").AbsoluteUri);
            void Externals(IHostApplicationBuilder builder)
            {
                // An observing fixture opens the product context's sessions on the probe's unpooled connection; otherwise they use the pool.
                if (fixture._observation is { } observation)
                    builder.RouteProductDatabase(fault is null ? [observation.Probe.Closure] : [observation.Probe.Closure, fault]);
                else if (fault is not null) builder.InterceptProductDatabase(fault);
                builder.ReplaceForTest<ForgeOrigins>(ProfileHost.Owner, ServiceDescriptor.Singleton(origins));
                builder.TrustHttpClient<ForgeAdaptersComponent, ForgeHttp>(fixture._certificates.Root);
                if (time is not null) builder.ReplaceTime(time);
            }
            fixture._transport = await AccessTransport.StartAsync(fixture.Identity, register, connectionOverride: runtime, time: time,
                channel: InvocationChannel.Browser, configuration: configuration, files: files => files.ActivateSecretKey("forge-test", fixture._encryptionKey),
                overrides: builder =>
            {
                Externals(builder);
                overrides?.Invoke(builder);
            });
            fixture._worker = WorkerOperations(runtime, await fixture.Identity.Database.CreateAuthenticationConnectionAsync(), fixture._encryptionKey,
                configuration, builder =>
                {
                    Externals(builder);
                    builder.Services.AddSingleton(fixture.Jobs.Operations);
                    workerOverrides?.Invoke(builder);
                });
            await fixture._worker.StartAsync();
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }
    /// <summary>
    /// The Worker's operation handlers with the forge adapters, product secrets, build input limits and the publish of events, composed as a
    /// component slice without Corfedo Work's host: the fixture runs the Worker's jobs itself under attempts of <see cref="Jobs"/>, whose operations the handlers request with.
    /// </summary>
    private static IHost WorkerOperations(string connection, string authentication, byte[] key, IReadOnlyDictionary<string, string?>? configuration,
        Action<IHostApplicationBuilder> externals)
    {
        var secrets = System.IO.Directory.CreateTempSubdirectory("corfedo-worker-").FullName;
        File.WriteAllBytes(Path.Combine(secrets, "forge-test.key"), key);
        File.WriteAllText(Path.Combine(secrets, "active-key"), "forge-test\n");
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Corfedo"] = connection, ["ConnectionStrings:Authentication"] = authentication, ["Secrets:KeyDirectory"] = secrets
        });
        builder.Configuration.AddInMemoryCollection(configuration ?? new Dictionary<string, string?>());
        var manifest = builder.ComposeForTest(root => root.Requires<Corfedo.Host.Roles.WorkerHost>().Requires<Corfedo.Features.Sources.Forge.Composition.ForgeAdapters>()
            .Requires<Corfedo.Features.Repositories.Composition.RepositorySettings>().Requires<Corfedo.Features.Indexing.Composition.IndexingSettings>()
            .Requires<Corfedo.Runtime.Security.Composition.ProductSecrets>().Requires<Corfedo.Runtime.Execution.Composition.OperationInvocation>()
            .Requires<Corfedo.Runtime.Scheduling.Composition.DurableEvents>(),
            Corfedo.Contracts.Hosting.Stages.Order, Corfedo.Testing.Composition.ComponentHost.Owner);
        // Synchronization publishes the repositories' catalogue changes as event jobs.
        Corfedo.Host.Composition.PlatformHost.ApplyAdapters(builder, manifest);
        externals(builder);
        var host = builder.Build();
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(() => System.IO.Directory.Delete(secrets, true));
        return host;
    }

    /// <summary>A Control process's forge externals: the provider's origins, and the forge HTTP client's trust of the provider's certificate.</summary>
    public void ConfigureControl(IHostApplicationBuilder builder)
    {
        builder.ReplaceForTest<ForgeOrigins>(ProfileHost.Owner, ServiceDescriptor.Singleton(new ForgeOrigins((_, _) => new Uri(_provider!.Address, "/api/v3/").AbsoluteUri)));
        builder.TrustHttpClient<ForgeAdaptersComponent, ForgeHttp>(_certificates.Root);
    }

    /// <summary>A Control process's files: the product secret key of the Gateway, so it reads the forge credentials the Gateway stored.</summary>
    public void ControlFiles(ProfileFiles files) => files.ActivateSecretKey("forge-test", _encryptionKey);
    // Freeze the last database clock estimate before advancing business time; live polling would recalibrate it to PostgreSQL time.
    public Task StopFeedAsync() => GatewayServices.GetRequiredService<Corfedo.Runtime.Changes.ChangeFeedListener>().StopAsync(CancellationToken.None);
    public async Task<RequestIndexBuildRequest> CreateBuildRequestAsync()
    {
        await DiscoverAsync(await CreateRuleAsync());
        var repository = Assert.Single((await Gateway(false).InvokeAsync(new ListRepositoriesRequest(), Identity.Authority)).Repositories);
        return new() { RepositoryId = repository.RepositoryId, ExpectedConfigurationRevision = 1, IdempotencyKey = Guid.NewGuid() };
    }
    /// <summary>Requests discovery with the rule and runs the connection's synchronization; returns the finished run.</summary>
    public Task<SyncActivitySnapshot> DiscoverAsync(DiscoveryRuleSnapshot rule, bool remote = false, InvocationAuthority? authority = null) =>
        DiscoverAsync(rule.ForgeConnectionId, rule.RuleId, remote, authority);

    public Task<SyncActivitySnapshot> DiscoverAsync(DiscoveryRule rule) => DiscoverAsync(rule.ForgeConnectionId, rule.RuleId);

    public async Task<SyncActivitySnapshot> DiscoverAsync(Guid connectionId, Guid ruleId, bool remote = false, InvocationAuthority? authority = null)
    {
        var run = (await Gateway(remote).InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = connectionId, Kind = SourceSyncKind.Discovery,
            RuleId = ruleId }, authority ?? Identity.Authority)).Run;
        await SynchronizeAsync(connectionId);
        return (await Gateway(false).InvokeAsync(new GetSyncActivityRequest { RunId = run.RunId }, Identity.Authority)).Run;
    }

    /// <summary>
    /// Runs the synchronization job of the connection's budget scope, each run under its own job attempt, while the job requests a follow-up,
    /// and returns the number of runs. Unless <paramref name="scheduled"/>, the schedules of the scope's connections count as just started, so
    /// only requested runs and the checks they cause execute.
    /// </summary>
    public async Task<int> SynchronizeAsync(Guid connectionId, bool scheduled = false, int maximumSlices = 100)
    {
        for (var slices = 1; ; slices++)
        {
            var result = await RunSyncSliceAsync(connectionId, scheduled);
            Assert.Equal(JobResultKind.Completed, result.Kind);
            if (await Jobs.ClearAsync(ForgeSync.Definition) == 0 || slices == maximumSlices) return slices;
        }
    }

    /// <summary>
    /// Runs the synchronization job of the connection's budget scope once under a job attempt, as the Worker would, after removing the scope's
    /// outstanding job. The job the run requests for the scope, its follow-up, is left outstanding.
    /// </summary>
    public async Task<JobResult> RunSyncSliceAsync(Guid connectionId, bool scheduled = false)
    {
        var ct = CancellationToken.None;
        var (scope, _) = await PrepareSliceAsync(connectionId, scheduled);
        foreach (var job in await Jobs.OutstandingAsync(ForgeSync.Definition, ct))
            if (job.MergeKey == ForgeSync.ScopeKey(scope)) await Jobs.ClearAsync(job.Id, ct);
        await using var hold = await Jobs.HoldAsync(cancellationToken: ct);
        // The transport's database options: the runtime role with the fixture's probe and fault interceptors.
        var services = GatewayServices;
        await using var db = new CorfedoDbContext(services.GetRequiredService<DbContextOptions<CorfedoDbContext>>(),
            new() { Kind = Corfedo.Data.Execution.DatabaseAccessKind.System });
        var disposition = await new ForgeSyncScopeExecutor(db, WorkerDestination, Jobs.Operations, services.GetRequiredService<TimeProvider>())
            .RunAsync(new() { BudgetScope = scope }, hold.Run, ct);
        return disposition.Result!;
    }

    /// <summary>Runs the dispatcher once under a job attempt and returns the outstanding jobs of the budget scopes, oldest first.</summary>
    public async Task<IReadOnlyList<TestJob>> DispatchAsync()
    {
        await using (var system = Identity.SystemDb())
        await using (var hold = await Jobs.HoldAsync())
            Assert.Equal(JobResultKind.Completed, (await new ForgeSyncDispatchExecutor(system, Jobs.Operations, TimeProvider.System)
                .RunAsync(new(), hold.Run, CancellationToken.None)).Result!.Kind);
        return await Jobs.OutstandingAsync(ForgeSync.Definition);
    }

    /// <summary>
    /// Runs one slice of the connection through the slice operation under a job attempt of its own, without the scope job, so tests can race
    /// slices that one scope job never runs at once. True when a slice ran.
    /// </summary>
    public async Task<bool> RunSliceOperationAsync(Guid connectionId)
    {
        var (scope, tenant) = await PrepareSliceAsync(connectionId, scheduled: false);
        await using var hold = await Jobs.HoldAsync();
        return await WorkerDestination.InvokeSystemAsync(new RunForgeSyncSlice { TenantId = tenant, ForgeConnectionId = connectionId, BudgetScope = scope,
            Job = hold.Run });
    }

    // The connection's budget scope and tenant. Unless scheduled, the schedules of the scope's connections count as just started.
    private async Task<(string Scope, Guid Tenant)> PrepareSliceAsync(Guid connectionId, bool scheduled)
    {
        var ct = CancellationToken.None;
        await using var system = Identity.SystemDb();
        var connections = system.ForgeConnections.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]);
        var connection = await connections.Where(x => x.ForgeConnectionId == connectionId).Select(x => new { x.BudgetScope, x.TenantId }).SingleAsync(ct);
        var now = GatewayServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (!scheduled)
            await connections.Where(x => x.BudgetScope == connection.BudgetScope).ExecuteUpdateAsync(x => x
                .SetProperty(c => c.ScheduledCheckAt, c => c.ScheduledCheckAt ?? now).SetProperty(c => c.ScheduledDiscoveryAt, c => c.ScheduledDiscoveryAt ?? now), ct);
        return (connection.BudgetScope, connection.TenantId);
    }

    // The jobs that the Gateway's and Worker's code under test requests.
    private static readonly Corfedo.Work.JobDefinition[] RequestedJobs =
    [
        ForgeSync.Definition, Corfedo.Intelligence.Dependencies.DependencyProjection.Definition,
        Corfedo.Intelligence.Dependencies.Packages.PackageDirectoryRollup.Definition, Corfedo.Intelligence.Dependencies.Packages.PackageDirectoryRollup.RebuildDefinition,
        Corfedo.Intelligence.Vulnerabilities.SecurityOverviewReadModel.Definition, Corfedo.Intelligence.Vulnerabilities.SecurityOverviewReadModel.RebuildDefinition,
        Corfedo.Intelligence.Dependencies.DependencyCleanup.TenantDefinition, Corfedo.Intelligence.Vulnerabilities.VulnerabilityAnalysis.Definition,
        Corfedo.Intelligence.Vulnerabilities.VulnerabilityAnalysis.FanOutDefinition, Corfedo.Intelligence.Vulnerabilities.UpgradeEvaluationJob.Definition,
        Corfedo.Intelligence.Advisories.AdvisorySync.FeedDefinition,
        // The Worker's operations publish events with these job operations.
        .. Corfedo.Generated.Subscriptions.Create().All.Select(x => x.Definition)
    ];

    public async ValueTask DisposeAsync()
    {
        foreach (var operation in _reads) operation.Dispose();
        if (_transport is not null) await _transport.DisposeAsync();
        if (_worker is not null) { await _worker.StopAsync(); _worker.Dispose(); }
        if (Jobs is not null) await Jobs.DisposeAsync();
        if (_provider is not null) await _provider.DisposeAsync();
        if (Identity is not null) await Identity.DisposeAsync();
        Encryption.Dispose(); _key.Dispose(); _certificates.Dispose();
    }
}
