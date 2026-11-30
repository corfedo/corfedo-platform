using Corfedo.Features.Sources.Forge;

namespace Corfedo.Features.Tests.Sources.Forge;

public sealed class ForgeBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly ForgeBucket Core = new() { Name = "core", Reader = ForgeLimitReaders.GitHub };
    private static readonly ForgeBucket GraphQL = new() { Name = "graphql", Reader = ForgeLimitReaders.GitHub };

    private static ForgeLimitObservation Row(string bucket, long? remaining, long? limit = 5000, int resetMinutes = 30, int? blockedMinutes = null) => new()
    {
        Bucket = bucket, Remaining = remaining, Limit = limit, ResetAt = Now.AddMinutes(resetMinutes),
        BlockedUntil = blockedMinutes is { } minutes ? Now.AddMinutes(minutes) : null, ObservedAt = Now.AddMinutes(-1)
    };

    // A bucket below the reserve or exhausted is refused until its reset; other buckets and unobserved ones are admitted.
    [Fact]
    public void A_bucket_is_refused_until_its_reset_while_exhausted_or_below_the_reserve()
    {
        var budget = new ForgeBudget([Row("core", 999), Row("graphql", 4000)], 0.2, Now);
        budget.Admit(GraphQL); budget.Admit(ForgeBucket.None); budget.Admit(new() { Name = "api", Reader = ForgeLimitReaders.GitLab });
        var refusal = Assert.Throws<ForgeBudgetRefusal>(() => budget.Admit(Core));
        Assert.Equal(("core", Now.AddMinutes(30)), (refusal.Bucket, refusal.Until));
        Assert.Same(refusal, budget.Refusal);
        // Without a reserve only an exhausted bucket is refused.
        new ForgeBudget([Row("core", 1)], 0, Now).Admit(Core);
        Assert.Throws<ForgeBudgetRefusal>(() => new ForgeBudget([Row("core", 0)], 0, Now).Admit(Core));
        // A passed reset or no reported reset admits.
        new ForgeBudget([Row("core", 0, resetMinutes: -1)], 0.2, Now).Admit(Core);
        new ForgeBudget([Row("core", 0) with { ResetAt = null }], 0.2, Now).Admit(Core);
    }

    // A hard block of any bucket refuses every request of the scope, including calls without an allowance.
    [Fact]
    public void A_hard_block_refuses_every_bucket_until_it_ends()
    {
        var budget = new ForgeBudget([Row("graphql", 4000, blockedMinutes: 5), Row("core", 4000)], 0.2, Now);
        foreach (var bucket in new[] { Core, GraphQL, ForgeBucket.None })
            Assert.Equal(Now.AddMinutes(5), Assert.Throws<ForgeBudgetRefusal>(() => budget.Admit(bucket)).Until);
        Assert.Equal("core", budget.Refusal!.Bucket);
        new ForgeBudget([Row("core", 4000, blockedMinutes: -1)], 0.2, Now).Admit(ForgeBucket.None);
    }

    // Each observation updates the budget: the newest allowance of a bucket wins and the furthest block is kept.
    [Fact]
    public void Newer_observations_update_admission()
    {
        var budget = new ForgeBudget([Row("core", 4000)], 0.2, Now);
        budget.Observe(Row("core", 999) with { ObservedAt = Now, Limit = null });
        Assert.Throws<ForgeBudgetRefusal>(() => budget.Admit(Core));
        budget.Observe(Row("core", 4500) with { ObservedAt = Now.AddMinutes(-2) });
        Assert.Throws<ForgeBudgetRefusal>(() => budget.Admit(Core));
        budget.Observe(Row("core", 4500) with { ObservedAt = Now.AddSeconds(1) });
        budget.Admit(Core);
        budget.Observe(Row("graphql", 4000, blockedMinutes: 2) with { ObservedAt = Now.AddMinutes(-5) });
        Assert.Equal(Now.AddMinutes(2), Assert.Throws<ForgeBudgetRefusal>(() => budget.Admit(Core)).Until);
    }

    // A refused lookup starts no further names; the result is the leading run of completed lookups.
    [Fact]
    public async Task A_refused_lookup_ends_the_lookups_with_the_leading_results()
    {
        var names = Enumerable.Range(0, 12).Select(x => "org/r" + x).ToArray();
        var results = await ForgeLookup.RunAsync(names, () => true, async (name, _) =>
        {
            await Task.Yield();
            if (name == "org/r5") throw new ForgeBudgetRefusal("core", Now);
            return new ForgeRepository { ExternalRepositoryId = name, Name = name, CloneUrl = "https://forge.example/" + name, Archived = false, Disabled = false,
                Fork = false, Visibility = Corfedo.Data.Entities.Catalog.RepositoryVisibility.Public };
        }, TestContext.Current.CancellationToken);
        Assert.Equal(names.Take(5), results.Select(x => x.Name));
    }
}
