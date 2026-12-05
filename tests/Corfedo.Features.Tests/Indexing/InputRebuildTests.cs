using System.Security.Cryptography;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Rebuilds;
using Corfedo.Features.Repositories;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Indexing.Claims;
using Corfedo.Features.Indexing.Requests;

namespace Corfedo.Features.Tests.Indexing;

// Rebuilds after input changes: the scan, the request under the repository lock, admission and the claim order and reserve.
[Trait("Category", "Integration")]
public sealed class InputRebuildTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Task<EngineControlFixture> ControlAsync(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, runtime: forge.RuntimeConnectionString);
    private static ClaimBuildsRequest Claim(RegisterNodeRequest node) => new() { Node = node.Node, AvailableSlots = node.Indexer.Slots };

    /// <summary>
    /// Discovers repositories 42.. and gives each a serving build at the forge's commit with the current inputs, as if indexed and published.
    /// </summary>
    private static async Task<long[]> ServingAsync(ForgeTestFixture forge, int count)
    {
        var repositories = Enumerable.Range(42, count).Select(id => ForgeTestFixture.Repository(id)).ToArray();
        forge.Pages[1] = new() { HasMore = false, Repositories = [.. repositories] };
        foreach (var repository in repositories) forge.BuildRepositories.Add(repository.ExternalRepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture), repository);
        await forge.DiscoverAsync(await forge.CreateRuleAsync());
        var listed = (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority, Ct)).Repositories;
        var ids = repositories.Select(x => listed.Single(r => r.Name == "forge.example/" + x.FullName).RepositoryId).ToArray();
        foreach (var id in ids)
        {
            var build = (await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = id, ExpectedConfigurationRevision = 1,
                IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, Ct)).Build;
            await AcceptAsync(forge, build.BuildId, serve: true);
        }
        return ids;
    }

    // Stands for an accepted attempt and, with serve, the publication that serves it.
    private static async Task AcceptAsync(ForgeTestFixture forge, Guid buildId, bool serve)
    {
        await using var db = forge.Identity.TenantDb();
        var build = await db.IndexBuilds.SingleAsync(x => x.BuildId == buildId, Ct);
        build.State = IndexBuildState.Accepted; build.AcceptedManifestHash = RandomNumberGenerator.GetBytes(32); build.CommittedAt = DateTimeOffset.UtcNow;
        if (serve) db.RepositoryPublications.Add(new() { TenantId = build.TenantId, RepositoryId = build.RepositoryId, TargetBuildId = build.BuildId,
            ServingBuildId = build.BuildId, ServingCommittedAt = build.CommittedAt, PublishedAt = DateTimeOffset.UtcNow, PublishedPolicyRevision = 1,
            PublishedReplicaCount = 1, PublishedRetentionSeconds = 60 });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task MaskAsync(Corfedo.Testing.Identity.IdentityFixture identity, Guid tenant, bool mask)
    {
        await using var db = identity.TenantDb(tenant);
        var row = await db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenant, Ct);
        if (row is null) db.TenantSettings.Add(row = new() { TenantId = tenant });
        row.MaskCredentials = mask; row.Revision++;
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<IndexBuild> DesiredAsync(ForgeTestFixture forge, long repository)
    {
        await using var db = forge.Identity.TenantDb();
        var generation = await db.Repositories.Where(x => x.RepositoryId == repository).Select(x => x.DesiredGeneration).SingleAsync(Ct);
        return await db.IndexBuilds.AsNoTracking().SingleAsync(x => x.RepositoryId == repository && x.Generation == generation, Ct);
    }

    private static ValueTask<InputRebuildOutcome> RequestAsync(EngineControlFixture control, Guid tenant, long repository) =>
        control.Destination.InvokeSystemAsync(new RequestInputRebuild { Candidate = new() { TenantId = tenant, RepositoryId = repository } }, Ct);

    // Turning masking off rebuilds every repository at its serving commit and ref with the new inputs, without asking the forge for a
    // revision; the rebuild has no requester, and requesting again changes nothing.
    [Fact]
    public async Task A_workspace_change_rebuilds_at_the_pinned_commit_without_the_forge()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repositories = await ServingAsync(forge, 2);
        await using var control = await ControlAsync(forge);
        var registration = EngineControlFixture.Registration(); registration.Indexer.Slots = 2;
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: Ct);
        var serving = await Task.WhenAll(repositories.Select(x => DesiredAsync(forge, x)));
        Assert.Empty(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        var revisions = 0; forge.DuringRevisionCall = () => { Interlocked.Increment(ref revisions); return Task.CompletedTask; };
        await MaskAsync(forge.Identity, forge.Identity.Tenant, false);

        var candidates = await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct);
        Assert.Equal(repositories, candidates.Select(x => x.RepositoryId));
        foreach (var candidate in candidates) Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, candidate.TenantId, candidate.RepositoryId));
        foreach (var (repository, previous) in repositories.Zip(serving))
        {
            var rebuild = await DesiredAsync(forge, repository);
            Assert.Equal(IndexBuildOrigin.InputsChanged, rebuild.Origin); Assert.Equal(IndexBuildState.Pending, rebuild.State);
            Assert.Equal(previous.PinnedCommit, rebuild.PinnedCommit); Assert.Equal(previous.RefSelector, rebuild.RefSelector);
            Assert.False(rebuild.CapturedSettings.MaskCredentials); Assert.NotEqual(previous.WorkspaceInputsHash, rebuild.WorkspaceInputsHash);
            Assert.Equal(previous.SettingsHash, rebuild.SettingsHash); Assert.Null(rebuild.RequestedBy);
            Assert.Equal(InputRebuildOutcome.Unchanged, await RequestAsync(control, forge.Identity.Tenant, repository));
        }
        Assert.Equal(0, revisions);
        Assert.Empty(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        await using var db = forge.Identity.TenantDb();
        var requested = await db.AuditEvents.Where(x => x.Action == "indexing.build.requested" && x.SourceName == RequestInputRebuildHandler.JobKind).CountAsync(Ct);
        Assert.Equal(2, requested);
    }

    // A renamed repository is rebuilt once at its serving commit and ref with its new name, without asking the forge for a revision; the
    // accepted build of the old name is stale like one at other inputs. Its progress counts it pending until the rebuild serves.
    [Fact]
    public async Task A_rename_rebuilds_at_the_pinned_commit_with_the_new_name()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repository = Assert.Single(await ServingAsync(forge, 1));
        await using var control = await ControlAsync(forge);
        await control.Client.RegisterNodeAsync(EngineControlFixture.Registration(), control.Headers(), cancellationToken: Ct);
        var serving = await DesiredAsync(forge, repository);
        Assert.Equal("corfedo/repo42", serving.RepositoryName);
        Assert.Empty(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        var revisions = 0; forge.DuringRevisionCall = () => { Interlocked.Increment(ref revisions); return Task.CompletedTask; };
        await using (var db = forge.Identity.TenantDb())
            await db.Repositories.Where(x => x.RepositoryId == repository)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.CurrentName, "corfedo/renamed").SetProperty(r => r.Revision, r => r.Revision + 1), Ct);
        Assert.Equal(new GetBuildInputProgressResponse { Current = 0, Paused = 0, Failed = 0, Pending = 1, Total = 1 },
            await forge.Gateway(false).InvokeAsync(new GetBuildInputProgressRequest(), forge.Identity.Authority, Ct));

        Assert.Equal(repository, Assert.Single(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct)).RepositoryId);
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, forge.Identity.Tenant, repository));
        var rebuild = await DesiredAsync(forge, repository);
        Assert.Equal(IndexBuildOrigin.InputsChanged, rebuild.Origin); Assert.Equal("corfedo/renamed", rebuild.RepositoryName);
        Assert.Equal(serving.PinnedCommit, rebuild.PinnedCommit); Assert.Equal(serving.RefSelector, rebuild.RefSelector);
        Assert.Equal(serving.SettingsHash, rebuild.SettingsHash); Assert.Equal(serving.WorkspaceInputsHash, rebuild.WorkspaceInputsHash);
        Assert.Equal(InputRebuildOutcome.Unchanged, await RequestAsync(control, forge.Identity.Tenant, repository));
        Assert.Empty(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        Assert.Equal(0, revisions);
    }

    // On → off → on: a pending or running rebuild is dropped and nothing is requested; an accepted one is rebuilt at its commit.
    [Theory]
    [InlineData(IndexBuildState.Pending)] [InlineData(IndexBuildState.Running)] [InlineData(IndexBuildState.Accepted)]
    public async Task Inputs_changing_back_drop_outstanding_rebuilds_and_rebuild_accepted_ones(IndexBuildState state)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repository = Assert.Single(await ServingAsync(forge, 1));
        await using var control = await ControlAsync(forge);
        await MaskAsync(forge.Identity, forge.Identity.Tenant, false);
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, forge.Identity.Tenant, repository));
        var rebuild = await DesiredAsync(forge, repository);
        if (state == IndexBuildState.Running)
        {
            await using var db = forge.Identity.TenantDb();
            await db.IndexBuilds.Where(x => x.BuildId == rebuild.BuildId).ExecuteUpdateAsync(x => x.SetProperty(b => b.State, IndexBuildState.Running), Ct);
        }
        if (state == IndexBuildState.Accepted) await AcceptAsync(forge, rebuild.BuildId, serve: false);
        await MaskAsync(forge.Identity, forge.Identity.Tenant, true);

        Assert.Equal(repository, Assert.Single(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct)).RepositoryId);
        var outcome = await RequestAsync(control, forge.Identity.Tenant, repository);
        var desired = await DesiredAsync(forge, repository);
        if (state == IndexBuildState.Accepted)
        {
            Assert.Equal(InputRebuildOutcome.Requested, outcome);
            Assert.Equal(IndexBuildState.Pending, desired.State); Assert.True(desired.CapturedSettings.MaskCredentials); Assert.Equal(rebuild.PinnedCommit, desired.PinnedCommit);
        }
        else
        {
            Assert.Equal(InputRebuildOutcome.Dropped, outcome);
            Assert.Equal(rebuild.BuildId, desired.BuildId); Assert.Equal(IndexBuildState.Unneeded, desired.State);
            Assert.Empty(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        }
    }

    // Restorable repositories come before stale ones whatever their IDs, so a deferred rebuild never stops a scan before its drops.
    [Fact]
    public async Task The_scan_lists_drops_before_stale_repositories()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repositories = await ServingAsync(forge, 2);
        await using var control = await ControlAsync(forge);
        var registration = EngineControlFixture.Registration(); registration.Indexer.Slots = 2;
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: Ct);
        var (stale, restorable) = (repositories.Min(), repositories.Max());
        await MaskAsync(forge.Identity, forge.Identity.Tenant, false);
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, forge.Identity.Tenant, restorable));
        await MaskAsync(forge.Identity, forge.Identity.Tenant, true);
        await using (var db = forge.Identity.TenantDb())
            await db.RepositoryIndexConfigurations.Where(x => x.RepositoryId == stale)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.SettingsHash, Enumerable.Repeat((byte)1, 32).ToArray()), Ct);

        var candidates = await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct);
        Assert.Equal([restorable, stale], candidates.Select(x => x.RepositoryId));
    }

    // A build at a newer output revision or build policy revision than this Control's was requested by a newer release during a rolling
    // update; one at a newer policy revision has another policy hash. Beside a serving build at this Control's revisions it is not
    // restorable: the scan leaves it alone, a request changes nothing and the build stays pending. A serving build at the newer revision
    // counts as current.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Builds_at_a_newer_output_or_policy_revision_are_left_alone(bool policy)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repository = Assert.Single(await ServingAsync(forge, 1));
        await using var control = await ControlAsync(forge);
        await control.Client.RegisterNodeAsync(EngineControlFixture.Registration(), control.Headers(), cancellationToken: Ct);
        var serving = await DesiredAsync(forge, repository);
        var pending = (await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository, ExpectedConfigurationRevision = 1,
            IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, Ct)).Build;
        async Task NewerAsync(Guid build)
        {
            await using var db = forge.Identity.TenantDb();
            await db.IndexBuilds.Where(x => x.BuildId == build).ExecuteUpdateAsync(x =>
            {
                if (policy) x.SetProperty(b => b.PolicyRevision, BuildInputs.PolicyRevision + 1).SetProperty(b => b.PolicyHash, SHA256.HashData("newer policy"u8));
                else x.SetProperty(b => b.OutputRevision, EngineCompatibility.OutputRevision + 1);
            }, Ct);
        }
        await NewerAsync(pending.BuildId);

        Assert.Empty(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        Assert.Equal(InputRebuildOutcome.Unchanged, await RequestAsync(control, forge.Identity.Tenant, repository));
        var desired = await DesiredAsync(forge, repository);
        Assert.Equal((pending.BuildId, IndexBuildState.Pending, serving.PinnedCommit), (desired.BuildId, desired.State, desired.PinnedCommit));

        await NewerAsync(serving.BuildId);
        Assert.Equal(new GetBuildInputProgressResponse { Current = 1, Paused = 0, Failed = 0, Pending = 0, Total = 1 },
            await forge.Gateway(false).InvokeAsync(new GetBuildInputProgressRequest(), forge.Identity.Authority, Ct));
        Assert.Empty(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
    }

    // A desired build at a newer output revision than this Control's is claimed only by indexers at its own revision: while the live
    // indexers are at this Control's revision its repository counts as paused, as without a live indexer, and as pending once an indexer
    // at the build's revision is live.
    [Fact]
    public async Task Progress_judges_a_build_at_a_newer_output_revision_by_the_indexers_at_its_revision()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repository = Assert.Single(await ServingAsync(forge, 1));
        await using var control = await ControlAsync(forge);
        await control.Client.RegisterNodeAsync(EngineControlFixture.Registration(), control.Headers(), cancellationToken: Ct);
        ValueTask<GetBuildInputProgressResponse> ProgressAsync() => forge.Gateway(false).InvokeAsync(new GetBuildInputProgressRequest(), forge.Identity.Authority, Ct);
        var pending = new GetBuildInputProgressResponse { Current = 0, Paused = 0, Failed = 0, Pending = 1, Total = 1 };
        await MaskAsync(forge.Identity, forge.Identity.Tenant, false);
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, forge.Identity.Tenant, repository));
        Assert.Equal(pending, await ProgressAsync());

        var newer = EngineCompatibility.OutputRevision + 1;
        await using (var db = forge.Identity.TenantDb())
            await db.IndexBuilds.Where(x => x.RepositoryId == repository && x.Origin == IndexBuildOrigin.InputsChanged)
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.OutputRevision, newer), Ct);
        Assert.Equal(pending with { Paused = 1, Pending = 0 }, await ProgressAsync());

        var indexer = EngineControlFixture.Registration(); indexer.Indexer.OutputRevision = (uint)newer;
        await control.Client.RegisterNodeAsync(indexer, control.Headers(), cancellationToken: Ct);
        Assert.Equal(pending, await ProgressAsync());
    }

    // The scan's SQL decides as BuildCommits.Decide does at the intended commit, for every combination of the desired build's state, commit
    // and inputs with the serving build's, for a Control at this release's build policy revision and for one at the next revision, to which
    // builds at this revision are older and builds at the next revision with another policy hash have the same revision.
    [Fact]
    public async Task The_scan_decides_as_Decide_does()
    {
        await using var identity = await Corfedo.Testing.Identity.IdentityFixture.CreateAsync();
        var options = new RepositoryOptions();
        // Each repository's current name is its own; a build of another name was requested before a rename.
        const string OldName = "corfedo/before-rename";
        BuildInputHashes Inputs(bool mask, byte[] settings, string name, int revision = EngineCompatibility.OutputRevision) =>
            BuildInputs.Hashes(settings, name, BuildInputs.Workspace(mask, options), revision);
        var settingsHash = BuildInputs.Settings(new RepositoryIndexSettings());
        var otherSettings = BuildInputs.Settings(new RepositoryIndexSettings { MaxFileBytes = 1024 });
        const int NewerPolicy = BuildInputs.PolicyRevision + 1;
        // Inputs under the build policy of the next revision, whose hash differs from this release's.
        BuildInputHashes Newer(BuildInputHashes inputs, bool newer = true) =>
            newer ? inputs with { PolicyRevision = NewerPolicy, PolicyHash = SHA256.HashData("newer policy"u8) } : inputs;
        string[] commits = [new('a', 40), new('b', 40)];
        var cases = new List<(long Repository, string Name, IndexBuild Desired, IndexBuild? Serving)>();
        await using (var db = identity.TenantDb())
        {
            IndexBuild Build(Repository repository, long generation, IndexBuildState state, string commit, BuildInputHashes inputs) => new()
            {
                BuildId = Guid.NewGuid(), TenantId = identity.Tenant, RepositoryId = repository.RepositoryId, Generation = generation, RequestIdempotencyKey = Guid.NewGuid(),
                Origin = IndexBuildOrigin.Manual, RequestedBy = identity.Actor, ConfigurationRevision = 1, RefSelector = "HEAD", PinnedCommit = commit, State = state,
                SettingsHash = inputs.SettingsHash, WorkspaceInputsHash = inputs.WorkspaceInputsHash, PolicyHash = inputs.PolicyHash, PolicyRevision = inputs.PolicyRevision, RepositoryName = inputs.RepositoryName,
                ArtifactFormat = 1, OutputRevision = inputs.OutputRevision, AcceptedManifestHash = state == IndexBuildState.Accepted ? new byte[32] : null, CommittedAt = state == IndexBuildState.Accepted ? DateTimeOffset.UtcNow : null,
                RequestedAt = DateTimeOffset.UtcNow
            };
            var number = 0;
            foreach (var state in Enum.GetValues<IndexBuildState>())
            foreach (var commit in commits)
            foreach (var desiredInputs in new Func<string, BuildInputHashes>[] { name => Inputs(true, settingsHash, name), name => Inputs(false, settingsHash, name),
                name => Inputs(true, otherSettings, name), name => Inputs(true, settingsHash, name, 0), name => Inputs(true, settingsHash, name, EngineCompatibility.OutputRevision + 1),
                name => Newer(Inputs(true, settingsHash, name)), _ => Inputs(true, settingsHash, OldName) })
            foreach (var serving in new (string Commit, bool Mask, int Revision, bool Renamed, bool NewerPolicy)?[] { null,
                (commits[0], true, EngineCompatibility.OutputRevision, false, false), (commits[0], false, EngineCompatibility.OutputRevision, false, false),
                (commits[1], true, EngineCompatibility.OutputRevision, false, false), (commits[0], true, 0, false, false),
                (commits[0], true, EngineCompatibility.OutputRevision + 1, false, false), (commits[0], true, EngineCompatibility.OutputRevision, true, false),
                (commits[0], true, EngineCompatibility.OutputRevision, false, true) })
            {
                var repository = CatalogTestData.NewRepository(identity.Tenant, $"decide-{number++}");
                db.Add(repository); await db.SaveChangesAsync(Ct);
                db.RepositoryIndexConfigurations.Add(new() { TenantId = identity.Tenant, RepositoryId = repository.RepositoryId,
                    Settings = IndexConfigurationValues.Store(new RepositoryIndexSettings()), SettingsHash = settingsHash });
                var served = serving is { } s ? Build(repository, 1, IndexBuildState.Accepted, s.Commit,
                    Newer(Inputs(s.Mask, settingsHash, s.Renamed ? OldName : repository.CurrentName, s.Revision), s.NewerPolicy)) : null;
                var desired = Build(repository, 2, state, commit, desiredInputs(repository.CurrentName));
                if (served is not null)
                {
                    db.IndexBuilds.Add(served);
                    db.RepositoryPublications.Add(new() { TenantId = identity.Tenant, RepositoryId = repository.RepositoryId, TargetBuildId = served.BuildId,
                        ServingBuildId = served.BuildId, ServingCommittedAt = served.CommittedAt, PublishedAt = DateTimeOffset.UtcNow, PublishedPolicyRevision = 1,
                        PublishedReplicaCount = 1, PublishedRetentionSeconds = 60 });
                }
                db.IndexBuilds.Add(desired); repository.DesiredGeneration = 2;
                await db.SaveChangesAsync(Ct);
                cases.Add((repository.RepositoryId, repository.CurrentName, desired, served));
            }
        }
        await using var system = identity.SystemDb();
        var workspaces = new Dictionary<Guid, WorkspaceBuildInputs> { [identity.Tenant] = BuildInputs.Workspace(true, options) };
        foreach (var policy in new[] { BuildInputs.PolicyRevision, NewerPolicy })
        {
            var decided = await ScanStaleBuildsHandler.DecisionsAsync(system, workspaces, EngineCompatibility.OutputRevision, policy, Ct);
            Assert.Equal(cases.Count, decided.Count);
            foreach (var (repository, name, desired, serving) in cases)
            {
                var current = Inputs(true, settingsHash, name) with { PolicyRevision = policy };
                var decision = BuildCommits.Intended(desired, serving) is { } intended ? BuildCommits.Decide(desired, serving, intended.PinnedCommit, current) : BuildDecision.Request;
                Assert.True((decision == BuildDecision.Restorable, decision == BuildDecision.Stale) == decided[repository],
                    $"Policy revision {policy}, {desired.State} at {desired.PinnedCommit[..1]}, serving {serving?.PinnedCommit[..1]}: Decide {decision}, SQL {decided[repository]}");
            }
        }
    }

    // The room counts claimable rebuilds: a deferred one counts, a blocked one (repository disabled, no eligible connection, more memory than
    // every live indexer) does not. Two concurrent requests at the edge of the room admit one.
    [Fact]
    public async Task Admission_counts_only_claimable_rebuilds_and_admits_one_at_the_edge()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repositories = await ServingAsync(forge, 5);
        await using var control = await ControlAsync(forge);
        var registration = EngineControlFixture.Registration(); registration.Indexer.Slots = 1;
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: Ct);
        await MaskAsync(forge.Identity, forge.Identity.Tenant, false);
        var tenant = forge.Identity.Tenant;

        var concurrent = await Task.WhenAll(repositories[..2].Select(x => RequestAsync(control, tenant, x).AsTask()));
        Assert.Equal([InputRebuildOutcome.Requested, InputRebuildOutcome.Deferred], concurrent.Order());
        var admitted = (await DesiredAsync(forge, repositories[0])).Origin == IndexBuildOrigin.InputsChanged ? repositories[0] : repositories[1];
        var waiting = admitted == repositories[0] ? repositories[1] : repositories[0];
        async Task UpdateAsync(Func<Corfedo.Data.Context.CorfedoDbContext, Task> change)
        {
            await using var db = forge.Identity.TenantDb(); await change(db); await db.SaveChangesAsync(Ct);
        }

        // A rebuild waiting for its claim time still counts.
        await UpdateAsync(db => db.IndexBuilds.Where(x => x.RepositoryId == admitted && x.Origin == IndexBuildOrigin.InputsChanged)
            .ExecuteUpdateAsync(x => x.SetProperty(b => b.DueAt, DateTimeOffset.UtcNow.AddHours(1)), Ct));
        Assert.Equal(InputRebuildOutcome.Deferred, await RequestAsync(control, tenant, waiting));
        // Disabled: blocked, so the next one is admitted.
        await UpdateAsync(db => db.Repositories.Where(x => x.RepositoryId == admitted).ExecuteUpdateAsync(x => x.SetProperty(r => r.IndexingEnabled, false), Ct));
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, tenant, waiting));
        // No eligible connection: blocked.
        await UpdateAsync(db => db.RepositoryConnections.Where(x => x.RepositoryId == waiting).ExecuteUpdateAsync(x => x.SetProperty(l => l.Eligible, false), Ct));
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, tenant, repositories[2]));
        // More memory than every live indexer: blocked.
        await UpdateAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.builds SET "CapturedSettings" = jsonb_set("CapturedSettings", ARRAY['MaxPartitionBytes'], to_jsonb(2147483647))
            WHERE "RepositoryId" = {repositories[2]} AND "Origin" = {(int)IndexBuildOrigin.InputsChanged}
            """, Ct));
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, tenant, repositories[3]));
        Assert.Equal(InputRebuildOutcome.Deferred, await RequestAsync(control, tenant, repositories[4]));
    }

    // Normal builds are claimed before rebuilds after input changes, whatever their request times; on a two-slot indexer concurrent
    // reservations hold at most one rebuild.
    [Fact]
    public async Task Claims_take_normal_builds_first_and_keep_a_reserve_on_every_indexer()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repositories = await ServingAsync(forge, 3);
        await using var control = await ControlAsync(forge);
        var registration = EngineControlFixture.Registration(); registration.Indexer.Slots = 2;
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: Ct);
        await MaskAsync(forge.Identity, forge.Identity.Tenant, false);
        foreach (var repository in repositories[..2]) Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, forge.Identity.Tenant, repository));
        await MaskAsync(forge.Identity, forge.Identity.Tenant, true);
        forge.BuildRepository = ForgeTestFixture.Repository(44);
        var manual = (await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repositories[2], ExpectedConfigurationRevision = 1,
            IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, Ct)).Build;

        var window = await control.Destination.InvokeSystemAsync(new SelectBuildCandidates { Caller = EngineControlFixture.Caller(), Input = Claim(registration) },
            cancellationToken: Ct);
        Assert.Equal(manual.BuildId, window[0].BuildId);
        Assert.Equal(3, window.Length);
        var reserved = await Task.WhenAll(window[1..].Select(candidate => control.Destination.InvokeSystemAsync(new ReserveBuildClaim
            { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(registration) }, Ct).AsTask()));
        Assert.Single(reserved.OfType<PreparedBuildClaim>());
        Assert.NotNull(await control.Destination.InvokeSystemAsync(new ReserveBuildClaim
            { Caller = EngineControlFixture.Caller(), Candidate = window[0], Input = Claim(registration) }, Ct));
    }

    // A new target output revision makes every serving build stale: each repository is rebuilt once at its commit, the rebuild captures the
    // target, and only an indexer at the target claims it and counts towards the room.
    [Fact]
    public async Task A_target_change_rebuilds_every_repository_once_on_indexers_at_the_target()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repositories = await ServingAsync(forge, 2);
        var target = EngineCompatibility.OutputRevision + 1;
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl,
            files: forge.ControlFiles, runtime: forge.RuntimeConnectionString,
            configuration: new Dictionary<string, string?> { ["Indexing:Builds:OutputRevision"] = target.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var previous = EngineControlFixture.Registration(); previous.Indexer.Slots = 2;
        await control.Client.RegisterNodeAsync(previous, control.Headers(), cancellationToken: Ct);
        var tenant = forge.Identity.Tenant;

        // No live indexer at the target: the room is 1, and the indexer at the previous revision is offered nothing.
        var first = Assert.Single(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, first.TenantId, first.RepositoryId));
        Assert.Empty(await control.Destination.InvokeSystemAsync(new SelectBuildCandidates { Caller = EngineControlFixture.Caller(), Input = Claim(previous) },
            cancellationToken: Ct));

        var current = EngineControlFixture.Registration(); current.Indexer.Slots = 2; current.Indexer.OutputRevision = (uint)target;
        await control.Client.RegisterNodeAsync(current, control.Headers(), cancellationToken: Ct);
        var window = await control.Destination.InvokeSystemAsync(new SelectBuildCandidates { Caller = EngineControlFixture.Caller(), Input = Claim(current) },
            cancellationToken: Ct);
        Assert.Equal(first.RepositoryId, Assert.Single(window).RepositoryId);
        var second = Assert.Single(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, second.TenantId, second.RepositoryId));
        foreach (var repository in repositories)
        {
            var rebuild = await DesiredAsync(forge, repository);
            Assert.Equal(IndexBuildOrigin.InputsChanged, rebuild.Origin); Assert.Equal(target, rebuild.OutputRevision);
            Assert.Equal(InputRebuildOutcome.Unchanged, await RequestAsync(control, tenant, repository));
        }
        Assert.Empty(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
    }

    // Each scan's rounds start after the workspace of the last admitted rebuild, so workspaces alternate when the room is smaller than
    // their number.
    [Fact]
    public async Task Scans_rotate_across_workspaces()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await ServingAsync(forge, 2);
        var identity = forge.Identity;
        await using (var db = identity.TenantDb(identity.OtherTenant))
        {
            foreach (var external in new[] { "other-1", "other-2" })
            {
                var repository = CatalogTestData.NewRepository(identity.OtherTenant, external);
                db.Add(repository); await db.SaveChangesAsync(Ct);
                var hash = BuildInputs.Settings(new RepositoryIndexSettings());
                db.RepositoryIndexConfigurations.Add(new() { TenantId = identity.OtherTenant, RepositoryId = repository.RepositoryId,
                    Settings = IndexConfigurationValues.Store(new RepositoryIndexSettings()), SettingsHash = hash });
                var inputs = BuildInputs.Hashes(hash, repository.CurrentName, BuildInputs.Workspace(true, new RepositoryOptions()), EngineCompatibility.OutputRevision);
                var build = new IndexBuild { BuildId = Guid.NewGuid(), TenantId = identity.OtherTenant, RepositoryId = repository.RepositoryId, Generation = 1,
                    RequestIdempotencyKey = Guid.NewGuid(), Origin = IndexBuildOrigin.Manual, RequestedBy = identity.Actor, ConfigurationRevision = 1, RefSelector = "HEAD",
                    PinnedCommit = new('c', 40), State = IndexBuildState.Accepted, SettingsHash = inputs.SettingsHash, WorkspaceInputsHash = inputs.WorkspaceInputsHash,
                    PolicyHash = inputs.PolicyHash, PolicyRevision = inputs.PolicyRevision, RepositoryName = inputs.RepositoryName, ArtifactFormat = 1, OutputRevision = inputs.OutputRevision, AcceptedManifestHash = new byte[32], CommittedAt = DateTimeOffset.UtcNow, RequestedAt = DateTimeOffset.UtcNow };
                db.IndexBuilds.Add(build); repository.DesiredGeneration = 1;
                db.RepositoryPublications.Add(new() { TenantId = identity.OtherTenant, RepositoryId = repository.RepositoryId, TargetBuildId = build.BuildId,
                    ServingBuildId = build.BuildId, ServingCommittedAt = build.CommittedAt, PublishedAt = DateTimeOffset.UtcNow, PublishedPolicyRevision = 1,
                    PublishedReplicaCount = 1, PublishedRetentionSeconds = 60 });
                await db.SaveChangesAsync(Ct);
            }
        }
        await using var control = await ControlAsync(forge);
        await MaskAsync(identity, identity.Tenant, false); await MaskAsync(identity, identity.OtherTenant, false);
        // Without a live indexer the room is 1.
        var first = Assert.Single(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct));
        var second = Assert.Single(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds { After = first.TenantId }, cancellationToken: Ct));
        var third = Assert.Single(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds { After = second.TenantId }, cancellationToken: Ct));
        Assert.NotEqual(first.TenantId, second.TenantId); Assert.Equal(first, third);
        // Without a workspace to start after, a scan starts after the workspace of the newest rebuild after input changes.
        await using var system = identity.SystemDb();
        foreach (var (rebuilt, next) in new[] { (first, second), (second, first) })
        {
            await system.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE indexing.builds SET "Origin" = {(int)IndexBuildOrigin.InputsChanged}, "RequestedBy" = NULL, "RequestedAt" = clock_timestamp()
                WHERE "BuildId" = (SELECT "BuildId" FROM indexing.builds WHERE "TenantId" = {rebuilt.TenantId} ORDER BY "BuildId" LIMIT 1)
                """, Ct);
            Assert.Equal(next, Assert.Single(await control.Destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: Ct)));
        }
    }

    // Each repository with a serving build is counted once, by the first state that applies; a repository without one is left out.
    [Fact]
    public async Task Progress_counts_each_serving_repository_in_one_state()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var repositories = await ServingAsync(forge, 6);
        await using var control = await ControlAsync(forge);
        var registration = EngineControlFixture.Registration(); registration.Indexer.Slots = 4;
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: Ct);
        ValueTask<GetBuildInputProgressResponse> ProgressAsync() => forge.Gateway(false).InvokeAsync(new GetBuildInputProgressRequest(), forge.Identity.Authority, Ct);
        Assert.Equal(new GetBuildInputProgressResponse { Current = 6, Paused = 0, Failed = 0, Pending = 0, Total = 6 }, await ProgressAsync());

        await MaskAsync(forge.Identity, forge.Identity.Tenant, false);
        foreach (var repository in repositories[..3]) Assert.Equal(InputRebuildOutcome.Requested, await RequestAsync(control, forge.Identity.Tenant, repository));
        await using (var db = forge.Identity.TenantDb())
        {
            // Current: the rebuild serves. Failed: the rebuild failed. Pending: a rebuild is pending, or none was admitted yet.
            var current = await DesiredAsync(forge, repositories[0]);
            await AcceptAsync(forge, current.BuildId, serve: false);
            await db.RepositoryPublications.Where(x => x.RepositoryId == repositories[0])
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.ServingBuildId, current.BuildId).SetProperty(p => p.TargetBuildId, current.BuildId), Ct);
            await db.IndexBuilds.Where(x => x.RepositoryId == repositories[1] && x.Origin == IndexBuildOrigin.InputsChanged)
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.State, IndexBuildState.Failed), Ct);
            // Paused: indexing disabled, or the settings need more memory than every live indexer has.
            await db.Repositories.Where(x => x.RepositoryId == repositories[3]).ExecuteUpdateAsync(x => x.SetProperty(r => r.IndexingEnabled, false), Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE catalog.index_configuration SET "Settings" = jsonb_set("Settings", ARRAY['MaxPartitionBytes'], to_jsonb(2147483647))
                WHERE "RepositoryId" = {repositories[4]}
                """, Ct);
            // Without a serving build: left out.
            await db.RepositoryPublications.Where(x => x.RepositoryId == repositories[5]).ExecuteDeleteAsync(Ct);
        }
        Assert.Equal(new GetBuildInputProgressResponse { Current = 1, Paused = 2, Failed = 1, Pending = 1, Total = 5 }, await ProgressAsync());

        // Reading the progress requires SettingsRead.
        var withoutSettingsRead = forge.Identity.Authority with { Permissions = DelegatedPermissions.ActiveAll with {
            Tenant = TenantPermissions.ActiveAll & ~TenantPermissions.SettingsRead } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await forge.Gateway(false).InvokeAsync(new GetBuildInputProgressRequest(), withoutSettingsRead, Ct))).Code);
    }
}
