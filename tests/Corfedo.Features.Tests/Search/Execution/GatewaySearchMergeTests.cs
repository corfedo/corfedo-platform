using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using static Corfedo.Testing.Application.Search.ExecutionRoutes;
using Corfedo.Features.Engine;
using Google.Protobuf;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Unit")]
public sealed class GatewaySearchMergeTests
{
    // Order keys compare as unsigned bytes, a prefix first; the engine's keys put higher relevance first, then the file position.
    [Theory]
    [InlineData("unsigned")] [InlineData("prefix")] [InlineData("relevance")] [InlineData("repository")]
    [InlineData("partition")] [InlineData("file")]
    public void Order_keys_compare_as_unsigned_bytes(string field)
    {
        var position = new FilePosition { RepositoryId = 1, FileOrdinal = 7 };
        var (left, right) = field switch
        {
            "unsigned" => (ByteString.CopyFrom(1, 0x7f), ByteString.CopyFrom(1, 0x80)),
            "prefix" => (ByteString.CopyFrom(1), ByteString.CopyFrom(1, 0)),
            "relevance" => (EngineOrderKeys.File(10, position), EngineOrderKeys.File(9, position)),
            "repository" => (EngineOrderKeys.File(10, position), EngineOrderKeys.File(10, new FilePosition { RepositoryId = 300, FileOrdinal = 7 })),
            "partition" => (EngineOrderKeys.File(10, position), EngineOrderKeys.File(10, new FilePosition { RepositoryId = 1, Partition = 1, FileOrdinal = 7 })),
            _ => (EngineOrderKeys.File(10, position), EngineOrderKeys.File(10, new FilePosition { RepositoryId = 1, FileOrdinal = 256 })),
        };
        Assert.True(SearchRankComparer.Instance.Compare(left, right) < 0);
        Assert.True(SearchRankComparer.Instance.Compare(right, left) > 0);
        Assert.Equal(0, SearchRankComparer.Instance.Compare(left, ByteString.CopyFrom(left.ToByteArray())));
    }

    // The layout of each projection's keys: what a continuation of that projection must carry.
    [Fact]
    public void Continuation_keys_have_the_layout_of_their_projection()
    {
        var position = new FilePosition { RepositoryId = 1, FileOrdinal = 7 };
        Assert.True(SearchRankComparer.Layout(EngineOrderKeys.File(10, position), SearchResultType.FileMatch));
        Assert.True(SearchRankComparer.Layout(EngineOrderKeys.File(SearchResultType.FileName, 10, position), SearchResultType.FileName));
        Assert.True(SearchRankComparer.Layout(EngineOrderKeys.Repositories(1), SearchResultType.Repository));
        Assert.False(SearchRankComparer.Layout(EngineOrderKeys.File(10, position), SearchResultType.FileName));
        Assert.False(SearchRankComparer.Layout(EngineOrderKeys.Repositories(1), SearchResultType.FileMatch));
        Assert.False(SearchRankComparer.Layout(ByteString.CopyFrom([.. new byte[8], .. EngineOrderKeys.File(10, position).ToByteArray()]), SearchResultType.FileMatch));
        Assert.False(SearchRankComparer.Layout(EngineOrderKeys.Uses(position), SearchResultType.FileMatch));
    }

    // Arrival order does not change global winners; the next page starts strictly after the last delivered rank.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Merge_is_deterministic_and_continues_after_the_last_delivered_hit(bool reverse)
    {
        var plan = Plan(1, 2); var first = plan.Groups.Single(x => x.Builds[0].RepositoryId == 1); var second = plan.Groups.Single(x => x.Builds[0].RepositoryId == 2);
        var a = Page(first, Hit(first, 9), Hit(first, 5), Hit(first, 1)); var b = Page(second, Hit(second, 8), Hit(second, 4), Hit(second, 0));
        b.Next = b.Results[^1].File.Order;
        var merge = Merge(plan, Options(3), 2 * 1024 * 1024);
        if (reverse) { merge.Add(second, b); merge.Add(first, a); } else { merge.Add(first, a); merge.Add(second, b); }
        var result = merge.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal(new long[] { 9, 8, 5 }, result.Results.Select(Relevance));
        Assert.Equal(SearchRankComparer.Position(result.Results[^1]), result.Next);
        Assert.False(result.OutputTruncated);
        Assert.Equal(SearchGroupState.Continuable, result.Progress.Single(x => x.GroupId == first.Id).State);
        // The engine returns only ranks strictly after the delivered prefix.
        var replayPlan = plan with { Work = plan.Work.Where(x => x.Group == first).ToArray() };
        var replay = Merge(replayPlan, Options(3), 2 * 1024 * 1024, result.Next); replay.Add(first, Page(first, Hit(first, 1)));
        var next = replay.Finish(new HashSet<long> { 1 }, false);
        Assert.Equal(1, Relevance(Assert.Single(next.Results))); Assert.Equal(SearchGroupState.CompleteExhausted, Assert.Single(next.Progress).State);
        Assert.Null(next.Next);
    }

    // A page continues from its next, also when its budget stopped it, with or without results; a stopped page without a next is partial
    // and the last.
    [Theory]
    [InlineData("complete")] [InlineData("stopped")] [InlineData("stopped-next")] [InlineData("stopped-empty-next")]
    public void Stopped_pages_continue_from_their_next(string kind)
    {
        var plan = Plan(1); var group = Assert.Single(plan.Groups); var page = Page(group, Hit(group, 10)); ByteString? after = null;
        if (kind != "complete") page.Execution.PartialReasons.Add(PartialReason.WorkLimit);
        if (kind != "stopped") page.Next = page.Results[^1].File.Order;
        if (kind == "stopped-empty-next") { after = page.Results[0].File.Order; page.Results.Clear(); page.Next = Hit(group, 5).File.Order; }
        var merge = Merge(plan, Options(), 2 * 1024 * 1024, after); merge.Add(group, page);
        var result = merge.Finish(new HashSet<long> { 1 }, false); var progress = Assert.Single(result.Progress);
        Assert.Equal(kind == "stopped" ? SearchGroupState.Partial : SearchGroupState.Continuable, progress.State);
        Assert.Equal(kind == "stopped" ? null : page.Next, result.Next);
        Assert.Equal(after is null ? 1 : 0, result.Results.Count);
        Assert.False(result.OutputTruncated);
    }

    // A group's next is its frontier: the page holds the hits of every group ranked at or before the lowest frontier and continues from
    // it. The later hits of a finished group are left to a later page.
    [Fact]
    public void Pages_end_at_the_lowest_next_of_the_groups()
    {
        var plan = Plan(1, 2); var first = plan.Groups.Single(x => x.Builds[0].RepositoryId == 1); var second = plan.Groups.Single(x => x.Builds[0].RepositoryId == 2);
        var stopped = Page(first, Hit(first, 9), Hit(first, 7)); stopped.Execution.PartialReasons.Add(PartialReason.WorkLimit);
        stopped.Next = Hit(first, 6).File.Order;
        var merge = Merge(plan, Options(), 2 * 1024 * 1024);
        merge.Add(first, stopped); merge.Add(second, Page(second, Hit(second, 10), Hit(second, 8), Hit(second, 5), Hit(second, 3)));
        var result = merge.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal(new long[] { 10, 9, 8, 7 }, result.Results.Select(Relevance));
        Assert.Equal(stopped.Next, result.Next);
        Assert.All(result.Progress, x => Assert.Equal(SearchGroupState.Continuable, x.State));
        Assert.Equal([PartialReason.WorkLimit], result.Execution!.PartialReasons);
        Assert.False(result.OutputTruncated);
    }

    // A page filled by its size continues after its last hit, also when a group's frontier lies beyond it.
    [Fact]
    public void A_full_page_continues_after_its_last_hit_before_a_later_next()
    {
        var plan = Plan(1, 2); var first = plan.Groups.Single(x => x.Builds[0].RepositoryId == 1); var second = plan.Groups.Single(x => x.Builds[0].RepositoryId == 2);
        var stopped = Page(first, Hit(first, 9), Hit(first, 5)); stopped.Execution.PartialReasons.Add(PartialReason.WorkLimit);
        stopped.Next = Hit(first, 2).File.Order;
        var merge = Merge(plan, Options(3), 2 * 1024 * 1024);
        merge.Add(first, stopped); merge.Add(second, Page(second, Hit(second, 8), Hit(second, 7), Hit(second, 6)));
        var result = merge.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal(new long[] { 9, 8, 7 }, result.Results.Select(Relevance));
        Assert.Equal(SearchRankComparer.Position(result.Results[^1]), result.Next);
        Assert.All(result.Progress, x => Assert.Equal(SearchGroupState.Continuable, x.State));
    }

    // A group that answers without progress is left out of the page and does not hold the frontier: the page ends at the lowest next of
    // the other groups and continues from it, and the group's repositories are not searched, with its reasons.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void A_group_without_progress_is_left_out_and_does_not_hold_the_frontier(bool position)
    {
        var plan = Plan(1, 2); var first = plan.Groups.Single(x => x.Builds[0].RepositoryId == 1); var second = plan.Groups.Single(x => x.Builds[0].RepositoryId == 2);
        var after = position ? Hit(second, 20).File.Order : null;
        var hits = Page(second, Hit(second, 9), Hit(second, 8)); hits.Next = hits.Results[^1].File.Order;
        var merge = Merge(plan, Options(2), 2 * 1024 * 1024, after);
        merge.Unavailable(first, SearchCallFailure.Deadline, [PartialReason.Deadline]); merge.Add(second, hits);
        var result = merge.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal(new long[] { 9, 8 }, result.Results.Select(Relevance)); Assert.Equal(hits.Next, result.Next);
        var progress = result.Progress.Single(x => x.GroupId == first.Id);
        Assert.Equal((SearchGroupState.Unavailable, SearchCallFailure.Deadline), (progress.State, progress.Failure));
        Assert.Equal([PartialReason.Deadline], progress.PartialReasons);
        Assert.Equal(SearchGroupState.Continuable, result.Progress.Single(x => x.GroupId == second.Id).State);
        // When no group is still going, the page is the last.
        var alone = Merge(plan, Options(2), 2 * 1024 * 1024, after);
        alone.Unavailable(first, SearchCallFailure.Deadline, [PartialReason.Deadline]); alone.Unavailable(second, SearchCallFailure.ResourceLimit, [PartialReason.WorkLimit]);
        var none = alone.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Empty(none.Results); Assert.Null(none.Next);
        Assert.All(none.Progress, x => Assert.Equal(SearchGroupState.Unavailable, x.State));
    }

    // A skipped file is a gap that continuing does not fill, so the group is partial; its next still continues the page.
    [Fact]
    public void A_skipped_file_with_a_next_is_partial_and_continues()
    {
        var plan = Plan(1); var group = Assert.Single(plan.Groups);
        var page = Page(group, Hit(group, 9)); page.Execution.PartialReasons.Add(PartialReason.FilePolicySkip); page.Next = Hit(group, 5).File.Order;
        var merge = Merge(plan, Options(), 2 * 1024 * 1024); merge.Add(group, page);
        var result = merge.Finish(new HashSet<long> { 1 }, false);
        Assert.Equal(9, Relevance(Assert.Single(result.Results))); Assert.Equal(page.Next, result.Next);
        var progress = Assert.Single(result.Progress);
        Assert.Equal(SearchGroupState.Partial, progress.State); Assert.Equal([PartialReason.FilePolicySkip], progress.PartialReasons);
    }

    // Final authority applies before the page is cut. A group whose every repository was lost holds no frontier, so the results the
    // other groups returned for the repositories the caller keeps are delivered: group 1 returns 9 with a next at 7 and group 2 returns
    // 3 without a next; once repository 1 is lost, the page delivers 3 and is the last.
    [Fact]
    public void A_group_of_lost_repositories_holds_no_frontier()
    {
        var plan = Plan(1, 2); var revoked = plan.Groups.Single(x => x.Builds[0].RepositoryId == 1); var allowed = plan.Groups.Single(x => x.Builds[0].RepositoryId == 2);
        var stopped = Page(revoked, Hit(revoked, 9)); stopped.Next = Hit(revoked, 7).File.Order;
        var merge = Merge(plan, Options(), 2 * 1024 * 1024); merge.Add(revoked, stopped); merge.Add(allowed, Page(allowed, Hit(allowed, 3)));
        var all = merge.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal(new long[] { 9 }, all.Results.Select(Relevance)); Assert.Equal(stopped.Next, all.Next);
        var reduced = merge.Finish(new HashSet<long> { 2 }, false);
        Assert.True(reduced.ScopeReduced); Assert.Equal(new long[] { 3 }, reduced.Results.Select(Relevance)); Assert.Null(reduced.Next);
    }

    // A group that keeps a repository keeps its frontier, which bounds the results of the repositories it keeps. A frontier in a lost
    // repository is never signed: the page continues from its last delivered hit, without one from the position it started at, and on a
    // first page from the start of the order. A frontier in a kept repository continues the page.
    [Theory]
    [InlineData("frontier-kept")] [InlineData("frontier-lost")] [InlineData("nothing-delivered")] [InlineData("nothing-delivered-after")]
    public void A_mixed_group_keeps_its_frontier_but_never_signs_a_lost_repository(string kind)
    {
        var node = Node("shared"); using var budget = new ReadBudget(new(), null, null, CancellationToken.None);
        var plan = SearchExecutionGroups.Create(Snapshot(Route(1, [node]), Route(2, [node])), new(), budget, Search(Options()));
        var group = Assert.Single(plan.Groups);
        var after = kind == "nothing-delivered-after" ? Hit(group, 20, repository: 2).File.Order : null;
        var hit = kind.StartsWith("nothing", StringComparison.Ordinal) ? Hit(group, 9, repository: 1) : Hit(group, 9, repository: 2);
        var page = Page(group, hit, Hit(group, 8, repository: 1));
        page.Next = EngineOrderKeys.File(7, new FilePosition { RepositoryId = kind == "frontier-kept" ? 2u : 1u, FileOrdinal = 50 });
        var merge = Merge(plan, Options(), 2 * 1024 * 1024, after); merge.Add(group, page);
        var result = merge.Finish(new HashSet<long> { 2 }, false);
        Assert.True(result.ScopeReduced); Assert.All(result.Results, x => Assert.Equal(2ul, x.File.Position.RepositoryId));
        Assert.Equal(kind.StartsWith("nothing", StringComparison.Ordinal) ? [] : new long[] { 9 }, result.Results.Select(Relevance));
        Assert.Equal(kind switch
        {
            "frontier-kept" => page.Next, "frontier-lost" => hit.File.Order, "nothing-delivered" => SearchRankComparer.Start(1), _ => after
        }, result.Next);
        Assert.NotEqual(1ul, SearchRankComparer.Repository(result.Next!));
    }

    // A group stopped on its output size truncates the page only when its frontier is where the page ends.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Engine_output_truncation_counts_only_at_the_page_frontier(bool atFrontier)
    {
        var plan = Plan(1, 2); var a = plan.Groups.Single(x => x.Builds[0].RepositoryId == 1); var b = plan.Groups.Single(x => x.Builds[0].RepositoryId == 2);
        var stopA = Page(a, KeyedHit(a, 10)); stopA.Execution.PartialReasons.Add(PartialReason.WorkLimit); stopA.Next = Key(atFrontier ? 40u : 20u);
        var stopB = Page(b, KeyedHit(b, 15), KeyedHit(b, 30)); stopB.Execution.PartialReasons.Add(PartialReason.OutputTruncated); stopB.Next = Key(30);
        var merge = Merge(plan, Options(), 2 * 1024 * 1024); merge.Add(a, stopA); merge.Add(b, stopB);
        var result = merge.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal(atFrontier ? [10u, 15, 30] : [10u, 15], result.Results.Select(x => Key(x.File.Order)));
        Assert.Equal(Key(atFrontier ? 30u : 20u), result.Next);
        Assert.Equal(atFrontier, result.OutputTruncated);
    }

    // The byte allowance truncates the page only when the hit it left out ranks at or before the page frontier.
    [Fact]
    public void Platform_byte_cut_after_the_page_frontier_does_not_truncate_the_page()
    {
        var plan = Plan(1, 2); var a = plan.Groups.Single(x => x.Builds[0].RepositoryId == 1); var b = plan.Groups.Single(x => x.Builds[0].RepositoryId == 2);
        var size = KeyedHit(a, 10, 100).CalculateSize() + 8;
        var stopA = Page(a, KeyedHit(a, 10, 100)); stopA.Execution.PartialReasons.Add(PartialReason.WorkLimit); stopA.Next = Key(20);
        var merge = Merge(plan, Options(), 2 * size); merge.Add(a, stopA); merge.Add(b, Page(b, KeyedHit(b, 15, 100), KeyedHit(b, 30, 100)));
        var result = merge.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal([10u, 15], result.Results.Select(x => Key(x.File.Order)));
        Assert.Equal(Key(20), result.Next);
        Assert.False(result.OutputTruncated);
    }

    // Four groups answer each step with a full page, their last page, a stop with or without hits whose next lies on their own last hit,
    // on another group's hit or between hits, and, with failures, a step without progress or an unavailable group; byte allowances range
    // down to one hit. Every page delivers hits after its position in rank order; a page without a partial or unavailable group delivers
    // exactly the hits after its position up to its next, and a truncated page continues from its last hit. Following the continuations
    // delivers every hit at most once, and every hit when no group fails.
    [Theory]
    [InlineData(1, false)] [InlineData(2, false)] [InlineData(3, false)] [InlineData(5, false)]
    [InlineData(1, true)] [InlineData(2, true)] [InlineData(3, true)] [InlineData(5, true)]
    public void Following_continuations_delivers_every_hit_once_in_rank_order(int pageSize, bool failures)
    {
        var plan = Plan(1, 2, 3, 4); var seen = new HashSet<string>();
        for (var seed = 1; seed <= 60; seed++)
        {
            var random = new Random(seed * 7919 + pageSize);
            var keys = new HashSet<uint>();
            while (keys.Count < 25) keys.Add((uint)random.Next(1, 400));
            var hits = keys.Select(k => (Group: plan.Groups[random.Next(plan.Groups.Count)], Key: k, Path: random.Next(1, 400))).ToArray();
            var largest = hits.Max(h => KeyedHit(h.Group, h.Key, h.Path).CalculateSize() + 8);
            var bytes = random.Next(3) == 0 ? 2 * 1024 * 1024 : random.Next(largest, 4 * largest);
            ByteString? after = null; var delivered = new List<uint>();
            for (var pages = 0; ; pages++)
            {
                Assert.True(pages < 3000, $"seed {seed}: the chain must end");
                var merge = Merge(plan, Options(pageSize), bytes, after);
                foreach (var group in plan.Groups)
                {
                    var action = random.Next(failures ? 12 : 10);
                    if (action == 10) { merge.Unavailable(group); seen.Add("unavailable"); continue; }
                    if (action == 11) { merge.Unavailable(group, SearchCallFailure.Deadline, [PartialReason.Deadline]); seen.Add("no-progress"); continue; }
                    merge.Add(group, Step(group, hits, after, pageSize, random, seen));
                }
                var result = merge.Finish(new HashSet<long> { 1, 2, 3, 4 }, false);
                var got = result.Results.Select(x => Key(x.File.Order)).ToArray();
                var start = after is null ? 0u : Key(after);
                Assert.True(got.Zip(got.Skip(1)).All(p => p.First < p.Second) && got.All(k => k > start), $"seed {seed}: rank order after the position");
                var end = result.Next is { } n ? Key(n) : uint.MaxValue;
                if (result.Next is not null) Assert.True(end > start, $"seed {seed}: next advances");
                if (result.OutputTruncated)
                {
                    Assert.True(got.Length > 0 && end == got[^1], $"seed {seed}: a truncated page continues from its last hit");
                    seen.Add("truncated");
                }
                var expected = hits.Select(h => h.Key).Where(k => k > start && k <= end).Order().ToArray();
                if (!result.Progress.Any(x => x.State is SearchGroupState.Partial or SearchGroupState.Unavailable))
                    Assert.True(expected.SequenceEqual(got), $"seed {seed} page {pages}: expected ({start},{end}] [{string.Join(",", expected)}] got [{string.Join(",", got)}]");
                else Assert.True(got.All(expected.Contains), $"seed {seed}: a partial page delivers within its range");
                delivered.AddRange(got);
                if (result.Next is not { } next) break;
                after = next;
            }
            Assert.Equal(delivered.Count, delivered.Distinct().Count());
            if (!failures) Assert.Equal(hits.Select(x => x.Key).Order(), delivered);
        }
        // Every kind of step occurs in this configuration; the byte allowance cuts a page only when it holds more than one hit.
        string[] kinds = ["full", "last", "stop-empty", "stop-hits", "next-own-hit", "next-other-hit", "next-between-hits"];
        if (pageSize > 1) kinds = [.. kinds, "truncated"];
        if (failures) kinds = [.. kinds, "unavailable", "no-progress"];
        Assert.Empty(kinds.Except(seen));
    }

    // One engine step of a group: a full or last page, or a stop after the position with the hits up to its next, which lies at or after
    // its last hit and before its first hit it does not return, and may fall on another group's hit.
    private static SearchPage Step(SearchExecutionGroup group, (SearchExecutionGroup Group, uint Key, int Path)[] hits, ByteString? after,
        int pageSize, Random random, HashSet<string> seen)
    {
        var start = after is null ? 0u : Key(after);
        var rest = hits.Where(x => x.Group == group && x.Key > start).OrderBy(x => x.Key).ToArray();
        var page = Page(group);
        if (random.Next(2) == 0)
        {
            foreach (var hit in rest.Take(pageSize)) page.Results.Add(KeyedHit(group, hit.Key, hit.Path));
            if (rest.Length > pageSize) page.Next = Key(rest[pageSize - 1].Key);
            seen.Add(rest.Length > pageSize ? "full" : "last");
            return page;
        }
        var count = random.Next(Math.Min(pageSize, rest.Length) + 1);
        if (count == 0 && rest.Length > 0 && rest[0].Key == start + 1) count = 1;
        foreach (var hit in rest.Take(count)) page.Results.Add(KeyedHit(group, hit.Key, hit.Path));
        var low = count == 0 ? start + 1 : rest[count - 1].Key;
        var high = count < rest.Length ? rest[count].Key - 1 : low + 30;
        var candidates = hits.Select(x => x.Key).Where(k => k >= low && k <= high).ToArray();
        var next = candidates.Length > 0 && random.Next(2) == 0 ? candidates[random.Next(candidates.Length)] : (uint)random.NextInt64(low, (long)high + 1);
        page.Execution.PartialReasons.Add(random.Next(2) == 0 ? PartialReason.WorkLimit : PartialReason.Deadline);
        page.Next = Key(next);
        seen.Add(count == 0 ? "stop-empty" : "stop-hits");
        seen.Add(count > 0 && next == rest[count - 1].Key ? "next-own-hit"
            : hits.Any(x => x.Group != group && x.Key == next) ? "next-other-hit" : "next-between-hits");
        return page;
    }
    private static SearchResult KeyedHit(SearchExecutionGroup group, uint key, int path = 1)
    {
        var hit = Hit(group, 0L); hit.File.Position.FileOrdinal = key; hit.File.Order = Key(key); hit.File.File.Path = "src/" + new string('x', path);
        return hit;
    }
    private static ByteString Key(uint key)
    {
        var bytes = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, key); return ByteString.CopyFrom(bytes);
    }
    private static uint Key(ByteString key) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(key.Span);

    [Fact]
    public void Size_truncation_describes_only_the_current_page()
    {
        var plan = Plan(1);
        var group = Assert.Single(plan.Groups);
        var page = Page(group, Hit(group, 10));
        page.Execution.PartialReasons.Add(PartialReason.OutputTruncated);
        var merge = Merge(plan, Options(), 2 * 1024 * 1024);
        merge.Add(group, page);
        var result = merge.Finish(new HashSet<long> { 1 }, false);
        Assert.True(result.OutputTruncated);
        var next = Merge(plan, Options(), 2 * 1024 * 1024);
        next.Add(group, Page(group, Hit(group, 9)));
        Assert.False(next.Finish(new HashSet<long> { 1 }, false).OutputTruncated);
    }

    // Byte pressure keeps a rank prefix: a later small hit cannot leap over a better large hit that did not fit, and replay starts after the delivered prefix.
    [Fact]
    public void Byte_limit_never_skips_a_better_hit_for_a_smaller_later_hit()
    {
        var plan = Plan(1); var group = Assert.Single(plan.Groups);
        var large = Hit(group, 10); large.File.File.Path = new('x', 1000);
        var middle = Hit(group, 9); middle.File.File.Path = new('y', 1000); var small = Hit(group, 8);
        var merge = Merge(plan, Options(), large.CalculateSize() + small.CalculateSize() + 16);
        merge.Add(group, Page(group, large, middle, small)); var result = merge.Finish(new HashSet<long> { 1 }, false);
        Assert.Equal(10, Relevance(Assert.Single(result.Results)));
        var progress = Assert.Single(result.Progress); Assert.Equal(SearchGroupState.Continuable, progress.State);
        Assert.True(result.OutputTruncated); Assert.Equal(large.File.Order, result.Next);
    }

    // Access reduction removes protected hits, suppresses cross-scope work, and advances only the unchanged group's internal progress without refilling.
    [Fact]
    public void Confirmation_filter_removes_revoked_payload_and_scope_influenced_aggregates()
    {
        var node = Node("shared"); using var budget = new ReadBudget(new(), null, null, CancellationToken.None);
        var plan = SearchExecutionGroups.Create(Snapshot(Route(1, [node]), Route(2, [node])), new(), budget, Search(Options()));
        var group = Assert.Single(plan.Groups); var revoked = Hit(group, 10, repository: 1); var allowed = Hit(group, 9, repository: 2);
        var merge = Merge(plan, Options(1), 2 * 1024 * 1024); merge.Add(group, Page(group, revoked, allowed));
        var result = merge.Finish(new HashSet<long> { 2 }, false);
        Assert.True(result.ScopeReduced); Assert.Empty(result.Results); Assert.Null(result.Execution);
        // The kept hit the page size left out is not lost: the first page continues from the start of the order.
        Assert.Equal(SearchRankComparer.Start(1), result.Next);
        Assert.Equal(SearchGroupState.Continuable, Assert.Single(result.Progress).State);
    }

    // Unavailable logical members or unexecuted groups stay unavailable, while completed groups still contribute their ordered hits.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Missing_coverage_never_becomes_a_complete_empty_contribution(bool unindexed)
    {
        var plan = Plan(1, 2); var first = plan.Groups.Single(x => x.Builds[0].RepositoryId == 1);
        if (unindexed) plan = plan with { Work = plan.Work.Where(x => x.Group == first).ToArray(), UnavailableRepositories = [2] };
        var merge = Merge(plan, Options(), 2 * 1024 * 1024); merge.Add(first, Page(first, Hit(first, 1)));
        var result = merge.Finish(new HashSet<long> { 1, 2 }, false); Assert.Single(result.Results);
        if (!unindexed) Assert.Contains(result.Progress, x => x.State == SearchGroupState.Unavailable);
    }

    // Corrupt pins, ordering, references and next keys fail closed instead of entering a merged result or a signed position.
    [Theory]
    [InlineData("partition")] [InlineData("reference")] [InlineData("rank")] [InlineData("order")] [InlineData("empty-order")]
    [InlineData("next-before-hit")] [InlineData("next-before-after")] [InlineData("next-at-after")] [InlineData("next-length")]
    [InlineData("unspecified-reason")]
    public void Inconsistent_engine_pages_are_rejected(string fault)
    {
        var plan = Plan(1); var group = Assert.Single(plan.Groups); var page = Page(group, Hit(group, 2), Hit(group, 1)); ByteString? after = null;
        switch (fault)
        {
            case "partition": page.Results[0].File.Position.Partition = uint.MaxValue; break;
            case "reference": page.Results[0].File.Position.RepositoryId = 2; break;
            case "rank": page.Results[0].File.ContentMatch.Ranges[0].Start = page.Results[0].File.ContentMatch.Ranges[0].End + 1; break;
            case "order": page.Results[0].File.Order = page.Results[1].File.Order; break;
            case "empty-order": page.Results[0].File.Order = ByteString.Empty; break;
            case "next-before-hit": page.Next = page.Results[0].File.Order; break;
            case "next-before-after": page.Results.Clear(); after = Hit(group, 5).File.Order; page.Next = Hit(group, 6).File.Order; break;
            case "next-at-after": page.Results.Clear(); after = Hit(group, 5).File.Order; page.Next = after; break;
            case "next-length": page.Next = ByteString.CopyFrom(new byte[SearchRankComparer.MaximumKeyBytes + 1]); break;
            case "unspecified-reason": page.Execution.PartialReasons.Add(PartialReason.Unspecified); break;
        }
        Assert.Equal(FailureCode.Unavailable, Assert.Throws<OperationFailure>(() => Merge(plan, Options(), 2 * 1024 * 1024, after).Add(group, page)).Code);
    }

    // The same live query executes on every page; work describes only that page's execution.
    [Fact]
    public void Current_page_does_not_carry_partial_results_or_work_from_an_earlier_page()
    {
        var plan = Plan(1, 2);
        var first = plan.Groups[0];
        var second = plan.Groups[1];
        var merge = Merge(plan, Options(), 2 * 1024 * 1024);
        var partial = Page(first, Hit(first, 10));
        partial.Execution.PartialReasons.Add(PartialReason.WorkLimit);
        partial.Next = partial.Results[0].File.Order;
        merge.Add(first, partial);
        merge.Add(second, Page(second, Hit(second, 9)));
        Assert.Equal([PartialReason.WorkLimit], merge.Finish(new HashSet<long> { 1, 2 }, false).Execution!.PartialReasons);
        var after = SearchRankComparer.Position(Hit(second, 9));
        var next = Merge(plan, Options(), 2 * 1024 * 1024, after);
        next.Add(first, Page(first, Hit(first, 8)));
        next.Add(second, Page(second, Hit(second, 7)));
        var result = next.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal(2, result.Results.Count);
        Assert.Equal(200UL, result.Execution!.WorkUnits);
        Assert.Empty(result.Execution.PartialReasons);
        Assert.False(result.OutputTruncated);
        Assert.Throws<OperationFailure>(() => Merge(plan, Options(), 2 * 1024 * 1024, after).Add(second, Page(second, Hit(second, 9))));
    }

    // Every group's page names the texts the engine did not search alike, and the merged page carries them; a page that names other
    // texts than an earlier group's is inconsistent. A failed group names none.
    [Fact]
    public void Texts_not_searched_are_the_same_on_every_group_page()
    {
        var plan = Plan(1, 2, 3); var (first, second, third) = (plan.Groups[0], plan.Groups[1], plan.Groups[2]);
        SearchPage Named(SearchExecutionGroup group, long relevance, params string[] texts)
        {
            var page = Page(group, Hit(group, relevance)); page.UnsearchedTexts.Add(texts); return page;
        }
        var merge = Merge(plan, Options(), 2 * 1024 * 1024);
        merge.Unavailable(first);
        merge.Add(second, Named(second, 9, "fn", "it"));
        merge.Add(third, Named(third, 8, "fn", "it"));
        Assert.Equal(["fn", "it"], merge.Finish(new HashSet<long> { 1, 2, 3 }, false).UnsearchedTexts);
        var other = Merge(plan, Options(), 2 * 1024 * 1024);
        other.Add(second, Named(second, 9, "fn", "it"));
        Assert.Equal(FailureCode.Unavailable, Assert.Throws<OperationFailure>(() => other.Add(third, Named(third, 8, "fn"))).Code);
        var none = Merge(plan, Options(), 2 * 1024 * 1024);
        none.Add(second, Named(second, 9));
        Assert.Empty(none.Finish(new HashSet<long> { 1, 2, 3 }, false).UnsearchedTexts);
    }

    // Page objects and returned results are independent copies, so later transport-buffer mutation cannot change the retained winner or its progress.
    [Fact]
    public void Merge_owns_its_retained_payload_and_progress()
    {
        var plan = Plan(1); var group = Assert.Single(plan.Groups); var page = Page(group, Hit(group, 3), Hit(group, 2));
        var merge = Merge(plan, Options(1), 2 * 1024 * 1024); merge.Add(group, page);
        page.Results[0].File.File.Path = "changed"; page.Execution.WorkUnits = 99;
        var result = merge.Finish(new HashSet<long> { 1 }, false); Assert.Equal("src/code.cs", Assert.Single(result.Results).File.File.Path); Assert.Equal(100ul, result.Execution!.WorkUnits);
        result.Results[0].File.File.Path = "returned mutation"; result.Execution.WorkUnits = 999;
        var again = merge.Finish(new HashSet<long> { 1 }, false);
        Assert.Equal("src/code.cs", Assert.Single(again.Results).File.File.Path); Assert.Equal(100UL, again.Execution!.WorkUnits);
    }

    [Theory]
    [InlineData(SearchResultType.FileName)] [InlineData(SearchResultType.Repository)]
    public void Metadata_projections_preserve_identity_and_suppress_revoked_names(SearchResultType type)
    {
        var plan = Plan(1, 2); var options = Options(1); options.ResultType = type;
        var merge = Merge(plan, options, 1024);
        foreach (var group in plan.Groups)
        {
            var result = type == SearchResultType.Repository
                ? new SearchResult { Repository = new() { RepositoryId = (ulong)group.Builds[0].RepositoryId,
                    Order = EngineOrderKeys.Repositories((ulong)group.Builds[0].RepositoryId) } }
                : Hit(group, group.Builds[0].RepositoryId == 1 ? 10 : 9);
            if (result.File is { } file)
            { file.ContentMatch = null; file.Order = EngineOrderKeys.File(SearchResultType.FileName, Relevance(result), file.Position); }
            var page = Page(group, result); page.ResultType = type; merge.Add(group, page);
        }
        var complete = merge.Finish(new HashSet<long> { 1, 2 }, false);
        Assert.Equal(type, complete.ResultType); Assert.Single(complete.Results); Assert.NotNull(complete.Next);
        Assert.True(SearchRankComparer.Layout(complete.Next!, type));
        // Repository 2's result, which the page size left out, comes on a later page: the page continues from the start of the order.
        var reduced = merge.Finish(new HashSet<long> { 2 }, true);
        Assert.Empty(reduced.Results); Assert.True(reduced.ScopeReduced);
        Assert.Equal(SearchRankComparer.Start(type == SearchResultType.FileName ? (byte)2 : (byte)3), reduced.Next);
    }

    [Theory]
    [InlineData("projection")] [InlineData("variant")] [InlineData("build")]
    [InlineData("attempt")] [InlineData("length")] [InlineData("ranges-order")]
    [InlineData("range-cap")] [InlineData("chunk-bytes")] [InlineData("chunk-overlap")] [InlineData("highlight-boundary")]
    public void Malformed_substring_payloads_fail_before_retention(string fault)
    {
        var plan = Plan(1); var group = plan.Groups[0]; var options = Options(); var hit = Hit(group, 10);
        var page = Page(group, hit);
        switch (fault)
        {
            case "projection": page.ResultType = SearchResultType.FileName; break;
            case "variant": page.Results[0] = new() { Repository = new() { RepositoryId = 1 } }; break;
            case "build": hit.File.File.Build.Build.BuildId = EngineGuid.ToBytes(Guid.NewGuid()); break;
            case "attempt": hit.File.File.Build.Build.Attempt++; break;
            case "length": hit.File.FileLength = 5; break;
            case "ranges-order": hit.File.ContentMatch.Ranges.Add(new ByteRange { Start = 0, End = 1 }); break;
            case "range-cap": options.MaxRangesPerHit = 1; hit.File.ContentMatch.Ranges.Clear();
                hit.File.ContentMatch.Ranges.Add(new ByteRange { Start = 0, End = 1 });
                hit.File.ContentMatch.Ranges.Add(new ByteRange { Start = 2, End = 3 }); break;
            case "chunk-bytes": hit.File.ContentMatch.Chunks.Add(new SourceChunk { Range = new() { Start = 0, End = 1 }, Content = "é" }); break;
            case "chunk-overlap": hit.File.ContentMatch.Chunks.Add(new SourceChunk { Range = new() { Start = 3, End = 6 }, Content = "def" });
                hit.File.ContentMatch.Chunks.Add(new SourceChunk { Range = new() { Start = 0, End = 4 }, Content = "abcd" }); break;
            case "highlight-boundary": hit.File.ContentMatch.Ranges.Clear();
                hit.File.ContentMatch.Ranges.Add(new ByteRange { Start = 1, End = 2 });
                hit.File.ContentMatch.Chunks.Add(new SourceChunk { Range = new() { Start = 0, End = 2 }, Content = "é",
                    Highlights = { new ByteRange { Start = 1, End = 2 } } }); break;
        }
        Assert.Equal(FailureCode.Unavailable, Assert.Throws<OperationFailure>(() => Merge(plan, options, 1024).Add(group, page)).Code);
    }

    // A sym: hit highlights the declaration's name; its excerpt holds the header lines after it, and a header line cut from the
    // name's line is a chunk without highlights.
    [Fact]
    public void Declaration_excerpts_keep_header_lines_without_highlights()
    {
        var plan = Plan(1); var group = plan.Groups[0]; var hit = Hit(group, 10);
        const string header = "class Widget (x, y,\n  z) {\n", rest = "  a, b) {\n";
        hit.File.FileLength = (ulong)(header.Length + rest.Length);
        hit.File.ContentMatch.Ranges.Clear(); hit.File.ContentMatch.Ranges.Add(new ByteRange { Start = 6, End = 12 });
        hit.File.ContentMatch.Chunks.Add(new SourceChunk { Range = new() { Start = 0, End = (ulong)header.Length }, Content = header,
            StartLine = 1, EndLine = 2, Highlights = { new ByteRange { Start = 6, End = 12 } } });
        hit.File.ContentMatch.Chunks.Add(new SourceChunk { Range = new() { Start = (ulong)header.Length, End = hit.File.FileLength }, Content = rest,
            StartLine = 3, EndLine = 3 });
        var merge = Merge(plan, Options(), 1024); merge.Add(group, Page(group, hit));
        var content = Assert.Single(merge.Finish(new HashSet<long> { 1 }, false).Results).File.ContentMatch;
        Assert.Equal(new ByteRange { Start = 6, End = 12 }, Assert.Single(content.Ranges));
        Assert.Equal([1, 0], content.Chunks.Select(x => x.Highlights.Count));
    }

    [Fact]
    public void Chunks_best_first_keep_the_engine_order()
    {
        var plan = Plan(1); var group = plan.Groups[0]; var hit = Hit(group, 10);
        hit.File.ContentMatch.Chunks.Add(new SourceChunk { Range = new() { Start = 4, End = 6 }, StartLine = 3, EndLine = 3, Content = "ef" });
        hit.File.ContentMatch.Chunks.Add(new SourceChunk { Range = new() { Start = 0, End = 2 }, StartLine = 1, EndLine = 1, Content = "ab" });
        var merge = Merge(plan, Options(), 1024);
        merge.Add(group, Page(group, hit));
        var result = Assert.Single(merge.Finish(new HashSet<long> { 1 }, false).Results);
        Assert.Equal([4UL, 0UL], result.File.ContentMatch.Chunks.Select(chunk => chunk.Range.Start));
    }

    // The engine checks an order key's layout; the gateway rejects only an empty or oversized one.
    [Fact]
    public void FileName_rejects_content_and_positions_are_bounded()
    {
        var plan = Plan(1); var group = plan.Groups[0]; var options = Options(); options.ResultType = SearchResultType.FileName;
        var page = Page(group, Hit(group, 10)); page.ResultType = SearchResultType.FileName;
        Assert.Throws<OperationFailure>(() => Merge(plan, options, 1024).Add(group, page));
        Assert.Throws<OperationFailure>(() => Merge(plan, options, 1024, ByteString.Empty));
        Assert.Throws<OperationFailure>(() => Merge(plan, options, 1024, ByteString.CopyFrom(new byte[SearchRankComparer.MaximumKeyBytes + 1])));
    }

    private static SearchExecutionPlan Plan(params long[] repositories)
    {
        using var budget = new ReadBudget(new(), null, null, CancellationToken.None);
        return SearchExecutionGroups.Create(Snapshot(repositories.Select(id => Route(id, [Node("n" + id)])).ToArray()), new(), budget, Search(Options()));
    }
    private static TreeSearch Search(SearchOptions options) => new(new() { MatchAll = new() }, options);
    // The merge reads its options from the plan's strategy.
    private static SearchMerge Merge(SearchExecutionPlan plan, SearchOptions options, int maximumHitBytes, ByteString? searchAfter = null) =>
        new(plan with { Strategy = Search(options) }, maximumHitBytes, searchAfter);
    private static SearchOptions Options(int size = 20) => new()
        { ResultType = SearchResultType.FileMatch, MaxRangesPerHit = 32, PageSize = (uint)size, MaxFileBytes = 1024, SnippetBytes = 512 };
    private static SearchPage Page(SearchExecutionGroup group, params SearchResult[] hits) => new()
    {
        ResultType = SearchResultType.FileMatch, Results = { hits }, Execution = new() { WorkUnits = 100, ArtifactsExamined = 1 }
    };
    private static SearchResult Hit(SearchExecutionGroup group, long relevance, long? repository = null)
    {
        var pin = group.Pins().Pins().First(x => repository is null || x.RepositoryId == (ulong)repository);
        var position = new FilePosition { RepositoryId = pin.RepositoryId, FileOrdinal = (uint)(100 - relevance) };
        return new() { File = new() { FileLength = 6, File = new() { Build = pin.Clone(), Path = "src/code.cs" },
            ContentMatch = new() { Ranges = { new ByteRange { Start = 0, End = 6 } } },
            Position = position, Order = EngineOrderKeys.File(relevance, position) } };
    }
    // Hits of this fixture lie at file ordinal 100 - relevance.
    private static long Relevance(SearchResult result) => 100 - result.File.Position.FileOrdinal;
}
