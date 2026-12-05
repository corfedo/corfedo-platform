using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Repositories;
using Corfedo.Features.Indexing.Requests;

namespace Corfedo.Features.Tests.Indexing.Requests;

[Trait("Category", "Unit")]
public sealed class BuildDecisionTests
{
    private static readonly string A = new('a', 40), B = new('b', 40);
    // Workspace inputs with credential masking on and off.
    private static readonly BuildInputHashes On = Inputs(BuildInputs.Workspace(true, new())), Off = Inputs(BuildInputs.Workspace(false, new()));

    private static BuildInputHashes Inputs(WorkspaceBuildInputs workspace) => BuildInputs.Hashes(BuildInputs.Settings(new Corfedo.Contracts.Repositories.RepositoryIndexSettings()),
        "acme/service", workspace, Corfedo.Features.Engine.EngineCompatibility.OutputRevision);
    private static IndexBuild Build(IndexBuildState state, string commit, BuildInputHashes inputs) => new() { State = state, PinnedCommit = commit,
        SettingsHash = inputs.SettingsHash, WorkspaceInputsHash = inputs.WorkspaceInputsHash, PolicyHash = inputs.PolicyHash, PolicyRevision = inputs.PolicyRevision, RepositoryName = inputs.RepositoryName,
        ArtifactFormat = Corfedo.Features.Engine.EngineCompatibility.BuildArtifactFormat, OutputRevision = inputs.OutputRevision };
    private static IndexBuild Serving(string commit, BuildInputHashes inputs) => Build(IndexBuildState.Accepted, commit, inputs);

    // Row 1: no desired build.
    [Fact]
    public void Without_a_desired_build_the_commit_is_requested() =>
        Assert.Equal(BuildDecision.Request, BuildCommits.Decide(null, null, A, On));

    // Rows 2 and 3: the desired build at the observed commit and inputs.
    [Theory]
    [InlineData(IndexBuildState.Pending, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Running, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Accepted, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Failed, BuildDecision.FailedAtInputs)]
    [InlineData(IndexBuildState.Superseded, BuildDecision.Request)]
    public void The_desired_build_at_the_commit_and_inputs_decides_by_its_state(IndexBuildState state, BuildDecision expected)
    {
        Assert.Equal(expected, BuildCommits.Decide(Build(state, A, On), null, A, On));
        // A serving build at the same commit and inputs does not change rows 2 and 3.
        Assert.Equal(expected, BuildCommits.Decide(Build(state, A, On), Serving(A, On), A, On));
    }

    // Row 4: an unneeded desired build rests on the serving build that has the commit and inputs.
    [Fact]
    public void An_unneeded_build_is_covered_by_the_serving_build()
    {
        Assert.Equal(BuildDecision.Covered, BuildCommits.Decide(Build(IndexBuildState.Unneeded, A, Off), Serving(A, On), A, On));
        Assert.Equal(BuildDecision.Covered, BuildCommits.Decide(Build(IndexBuildState.Unneeded, B, On), Serving(A, On), A, On));
    }

    // Row 5: the serving build has the commit and inputs while the desired build is outstanding or failed.
    [Theory]
    [InlineData(IndexBuildState.Pending)] [InlineData(IndexBuildState.Running)] [InlineData(IndexBuildState.Failed)]
    public void An_outstanding_or_failed_build_the_serving_build_covers_is_restorable(IndexBuildState state)
    {
        // Inputs changed back (on, off, on) while the off build is outstanding.
        Assert.Equal(BuildDecision.Restorable, BuildCommits.Decide(Build(state, A, Off), Serving(A, On), A, On));
        // A ref moved back to the serving commit is row 5, not row 7.
        Assert.Equal(BuildDecision.Restorable, BuildCommits.Decide(Build(state, B, On), Serving(A, On), A, On));
    }

    // An accepted desired build is never restorable: it is or becomes the serving build, so other inputs make it stale.
    [Fact]
    public void An_accepted_build_at_other_inputs_is_stale_not_restorable() =>
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(IndexBuildState.Accepted, A, Off), Serving(A, On), A, On));

    // Row 6: the desired build at the observed commit with other inputs; an unneeded one stands for the serving build.
    [Theory]
    [InlineData(IndexBuildState.Pending)] [InlineData(IndexBuildState.Running)] [InlineData(IndexBuildState.Accepted)]
    [InlineData(IndexBuildState.Failed)] [InlineData(IndexBuildState.Superseded)]
    public void The_desired_build_at_the_commit_with_other_inputs_is_stale(IndexBuildState state)
    {
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(state, A, Off), null, A, On));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(state, A, Off), Serving(B, Off), A, On));
    }

    [Fact]
    public void An_unneeded_build_decides_with_the_serving_build_when_inputs_change_again()
    {
        // The serving build at A with masking on; the desired build at B was dropped when the ref moved back. Masking turns off: the serving
        // commit is stale, never the dropped commit.
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(IndexBuildState.Unneeded, B, On), Serving(A, On), A, Off));
        Assert.Equal(BuildDecision.Request, BuildCommits.Decide(Build(IndexBuildState.Unneeded, B, On), Serving(A, On), B, Off));
        Assert.Equal(A, BuildCommits.Intended(Build(IndexBuildState.Unneeded, B, On), Serving(A, On))!.PinnedCommit);
        Assert.Equal(B, BuildCommits.Intended(Build(IndexBuildState.Pending, B, On), Serving(A, On))!.PinnedCommit);
    }

    // Inputs change while a build of a newer commit than the serving one is outstanding: the newer commit keeps its intent and is rebuilt
    // with the current inputs, never falling back to the serving commit.
    [Theory]
    [InlineData(IndexBuildState.Pending)] [InlineData(IndexBuildState.Running)] [InlineData(IndexBuildState.Accepted)]
    public void A_newer_commit_keeps_its_intent_when_inputs_change(IndexBuildState state)
    {
        var desired = Build(state, B, Off); var serving = Serving(A, On);
        var commit = BuildCommits.Intended(desired, serving)!.PinnedCommit;
        Assert.Equal(B, commit);
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(desired, serving, commit, On));
    }

    // Row 7: the desired build at another commit, whatever the serving build has.
    [Theory]
    [InlineData(IndexBuildState.Pending)] [InlineData(IndexBuildState.Running)] [InlineData(IndexBuildState.Accepted)] [InlineData(IndexBuildState.Failed)]
    public void Another_commit_is_requested(IndexBuildState state)
    {
        Assert.Equal(BuildDecision.Request, BuildCommits.Decide(Build(state, B, On), null, A, On));
        Assert.Equal(BuildDecision.Request, BuildCommits.Decide(Build(state, B, On), Serving(B, On), A, On));
    }

    // Each scope, the build policy revision and the engine target (artifact format and output revision) take part in the comparison; a
    // policy at the same revision with another hash does not match.
    [Fact]
    public void Every_input_scope_and_the_engine_target_are_compared()
    {
        var build = Build(IndexBuildState.Pending, A, On);
        Assert.Equal(BuildDecision.Covered, BuildCommits.Decide(build, null, A, On));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(build, null, A, On with { SettingsHash = new byte[32] }));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(build, null, A, On with { PolicyHash = new byte[32] }));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(build, null, A, On with { PolicyRevision = On.PolicyRevision + 1 }));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(build, null, A, On with { RepositoryName = "acme/renamed" }));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(build, null, A, On with { RepositoryName = "Acme/Service" }));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(build, null, A, On with { OutputRevision = On.OutputRevision + 1 }));
        build.ArtifactFormat = 99;
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(build, null, A, On));
    }

    // A build at a newer output revision was requested by a newer release during a rolling update: it counts as targeting this release's
    // revision, so a pending one beside a serving build at this revision is covered, never restorable, and none is stale.
    [Theory]
    [InlineData(IndexBuildState.Pending, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Running, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Accepted, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Failed, BuildDecision.FailedAtInputs)]
    public void A_desired_build_at_a_newer_output_revision_matches(IndexBuildState state, BuildDecision expected)
    {
        var newer = On with { OutputRevision = On.OutputRevision + 1 };
        Assert.Equal(expected, BuildCommits.Decide(Build(state, A, newer), null, A, On));
        Assert.Equal(expected, BuildCommits.Decide(Build(state, A, newer), Serving(A, On), A, On));
        Assert.Equal(BuildDecision.Covered, BuildCommits.Decide(Build(IndexBuildState.Unneeded, B, On), Serving(A, newer), A, On));
    }

    // A build at an older output revision does not target this release's revision: it is stale, or restorable beside a serving build at it.
    [Theory]
    [InlineData(IndexBuildState.Pending)] [InlineData(IndexBuildState.Running)] [InlineData(IndexBuildState.Failed)]
    public void A_desired_build_at_an_older_output_revision_is_stale_or_restorable(IndexBuildState state)
    {
        var older = On with { OutputRevision = On.OutputRevision - 1 };
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(state, A, older), null, A, On));
        Assert.Equal(BuildDecision.Restorable, BuildCommits.Decide(Build(state, A, older), Serving(A, On), A, On));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(IndexBuildState.Accepted, A, older), Serving(A, On), A, On));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(IndexBuildState.Unneeded, B, On), Serving(A, older), A, On));
    }

    // A build at a newer build policy revision was requested by a newer release during a rolling update, under a policy with another hash: it
    // counts as built under this release's policy, so a pending one beside a serving build at this revision is covered, never restorable, and
    // none is stale.
    [Theory]
    [InlineData(IndexBuildState.Pending, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Running, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Accepted, BuildDecision.Covered)]
    [InlineData(IndexBuildState.Failed, BuildDecision.FailedAtInputs)]
    public void A_desired_build_at_a_newer_policy_revision_matches(IndexBuildState state, BuildDecision expected)
    {
        var newer = On with { PolicyRevision = On.PolicyRevision + 1, PolicyHash = new byte[32] };
        Assert.Equal(expected, BuildCommits.Decide(Build(state, A, newer), null, A, On));
        Assert.Equal(expected, BuildCommits.Decide(Build(state, A, newer), Serving(A, On), A, On));
        Assert.Equal(BuildDecision.Covered, BuildCommits.Decide(Build(IndexBuildState.Unneeded, B, On), Serving(A, newer), A, On));
    }

    // A build at an older build policy revision was not built under this release's policy, even with the same hash: it is stale, or
    // restorable beside a serving build at this revision.
    [Theory]
    [InlineData(IndexBuildState.Pending)] [InlineData(IndexBuildState.Running)] [InlineData(IndexBuildState.Failed)]
    public void A_desired_build_at_an_older_policy_revision_is_stale_or_restorable(IndexBuildState state)
    {
        var current = On with { PolicyRevision = On.PolicyRevision + 1 };
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(state, A, On), null, A, current));
        Assert.Equal(BuildDecision.Restorable, BuildCommits.Decide(Build(state, A, On), Serving(A, current), A, current));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(IndexBuildState.Accepted, A, On), Serving(A, current), A, current));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(IndexBuildState.Unneeded, B, current), Serving(A, On), A, current));
    }

    // Builds record the policy revision beside the policy hash, and Control releases order builds of other policies by the revision alone,
    // so the revision has to rise whenever the hash changes.
    [Fact]
    public void The_build_policy_hash_is_pinned_to_its_revision()
    {
        var hash = Convert.ToHexStringLower(BuildInputs.PolicyHash);
        Assert.True((BuildInputs.PolicyRevision, hash) == (1, "cd613a7fe377a469cf4d993e98f75ad176754c8fdb2667b7d5b0496ae6c5f3e6"),
            $"BuildInputs has policy revision {BuildInputs.PolicyRevision} and hash {hash}: when the build policy or its hashing changes, raise "
            + "BuildInputs.PolicyRevision and update the revision and hash expected here.");
    }

    // After a rename every build of the old name has other inputs: an accepted one serving the old name is stale like one at other settings,
    // never covered, and a build of the new name outstanding beside it is restorable once the repository's name changes back.
    [Theory]
    [InlineData(IndexBuildState.Pending)] [InlineData(IndexBuildState.Running)] [InlineData(IndexBuildState.Accepted)]
    public void Builds_of_the_old_name_are_stale_after_a_rename(IndexBuildState state)
    {
        var renamed = On with { RepositoryName = "acme/renamed" };
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(state, A, On), Serving(A, On), A, renamed));
        Assert.Equal(BuildDecision.Stale, BuildCommits.Decide(Build(state, A, On), null, A, renamed));
        Assert.Equal(state == IndexBuildState.Accepted ? BuildDecision.Stale : BuildDecision.Restorable,
            BuildCommits.Decide(Build(state, A, renamed), Serving(A, On), A, On));
    }

    // Builds target an output revision the pinned engine serves; a lower configured target is rejected.
    [Fact]
    public void A_build_target_below_the_served_output_revision_is_rejected()
    {
        new EngineIndexingOptions().Validate();
        Assert.Throws<InvalidOperationException>(() => new EngineIndexingOptions { OutputRevision = EngineCompatibility.MinimumOutputRevision - 1 }.Validate());
    }
}
