using System.Text.Json.Nodes;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Advisories;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Advisories.AdvisoryHarness;

namespace Corfedo.Intelligence.Tests.Advisories;

[Trait("Category", "Integration")]
public sealed class AdvisoryGroupingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A GHSA, a PYSEC and a GO record aliasing one CVE give one group with the same members and display ID whatever the
    // delivery order, alternating between two feeds, and also when delivered in one batch.
    [Fact]
    public async Task Alias_duplicates_give_one_group_in_every_delivery_order_and_across_feeds()
    {
        await using var h = await CreateAsync();
        int[][] orders = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];
        for (var set = 0; set <= orders.Length; set++)
        {
            var cve = $"CVE-2026-{1000 + set}";
            JsonObject[] records =
            [
                OsvFixtures.Record($"GHSA-{set}aaa-aaaa-aaaa", At(1), [cve]),
                OsvFixtures.Record($"PYSEC-2026-{set}", At(2), [cve], ecosystem: "PyPI"),
                OsvFixtures.Record($"GO-2026-{set}", At(3), [cve], ecosystem: "Go")
            ];
            if (set < orders.Length)
                for (var i = 0; i < 3; i++)
                {
                    await h.ApplyAsync(i % 2 == 0 ? "npm" : "PyPI", records[orders[set][i]]);
                    await h.AssertInvariantsAsync();
                }
            else await h.ApplyAsync("npm", records);
            var group = await h.GroupOfAsync(cve);
            Assert.Equal((cve, AdvisoryGroupState.Active), (group.DisplayId, group.State));
            Assert.Equal([cve, $"GHSA-{set}aaa-aaaa-aaaa", $"GO-2026-{set}", $"PYSEC-2026-{set}"], await h.MembersAsync(group.GroupId));
        }
        await using var db = h.Db();
        Assert.Equal(orders.Length + 1, await db.AdvisoryGroups.CountAsync(x => x.State == AdvisoryGroupState.Active, Ct));
    }

    // A GHSA-only group that gains a CVE alias keeps its group ID; the display ID becomes the CVE and no other group appears.
    [Fact]
    public async Task A_new_CVE_alias_changes_the_display_ID_of_the_same_group()
    {
        await using var h = await CreateAsync();
        await h.ApplyAsync("npm", OsvFixtures.Record("GHSA-xxxx-xxxx-xxxx", At(1)));
        var before = await h.GroupOfAsync("GHSA-xxxx-xxxx-xxxx");
        Assert.Equal("GHSA-xxxx-xxxx-xxxx", before.DisplayId);
        await h.ApplyAsync("npm", OsvFixtures.Record("GHSA-xxxx-xxxx-xxxx", At(2), ["CVE-2026-5000"]));
        var after = await h.GroupOfAsync("CVE-2026-5000");
        Assert.Equal((before.GroupId, "CVE-2026-5000"), (after.GroupId, after.DisplayId));
        Assert.True(after.Revision > before.Revision);
        await using var db = h.Db();
        Assert.Equal(1, await db.AdvisoryGroups.CountAsync(Ct));
        await h.AssertInvariantsAsync();
    }

    // A record linking two groups merges them into the older group; removing the link splits the other part off into a new
    // group that names the survivor. Revisions increase with every change.
    [Fact]
    public async Task Linking_records_merge_into_the_older_group_and_removing_the_link_splits()
    {
        await using var h = await CreateAsync();
        await h.ApplyAsync("npm", OsvFixtures.Record("GHSA-aaaa-aaaa-aaaa", At(1), ["CVE-2026-0001"]));
        await h.ApplyAsync("npm", OsvFixtures.Record("GHSA-bbbb-bbbb-bbbb", At(1), ["CVE-2026-0002"]));
        var a = await h.GroupOfAsync("CVE-2026-0001");
        var b = await h.GroupOfAsync("CVE-2026-0002");
        Assert.True(a.GroupId < b.GroupId);

        await h.ApplyAsync("PyPI", OsvFixtures.Record("PYSEC-2026-1", At(2), ["CVE-2026-0001", "CVE-2026-0002"], ecosystem: "PyPI"));
        await h.AssertInvariantsAsync();
        var merged = await h.GroupOfAsync("CVE-2026-0002");
        Assert.Equal((a.GroupId, "CVE-2026-0001"), (merged.GroupId, merged.DisplayId));
        Assert.Equal(["CVE-2026-0001", "CVE-2026-0002", "GHSA-aaaa-aaaa-aaaa", "GHSA-bbbb-bbbb-bbbb", "PYSEC-2026-1"], await h.MembersAsync(a.GroupId));
        await using (var db = h.Db())
        {
            var loser = await db.AdvisoryGroups.SingleAsync(x => x.GroupId == b.GroupId, Ct);
            Assert.Equal((AdvisoryGroupState.Merged, a.GroupId), (loser.State, loser.MergedIntoGroupId!.Value));
            Assert.True(loser.Revision > b.Revision && merged.Revision > b.Revision);
        }

        await h.ApplyAsync("PyPI", OsvFixtures.Record("PYSEC-2026-1", At(3), ["CVE-2026-0001"], ecosystem: "PyPI"));
        await h.AssertInvariantsAsync();
        var survivor = await h.GroupOfAsync("CVE-2026-0001");
        var split = await h.GroupOfAsync("CVE-2026-0002");
        Assert.Equal(a.GroupId, survivor.GroupId);
        Assert.Equal(["CVE-2026-0001", "GHSA-aaaa-aaaa-aaaa", "PYSEC-2026-1"], await h.MembersAsync(a.GroupId));
        Assert.Equal(["CVE-2026-0002", "GHSA-bbbb-bbbb-bbbb"], await h.MembersAsync(split.GroupId));
        Assert.True(split.GroupId > b.GroupId);
        Assert.Equal((a.GroupId, "CVE-2026-0002"), (split.SplitFromGroupId!.Value, split.DisplayId));
        Assert.True(survivor.Revision > merged.Revision && split.Revision > merged.Revision);
    }

    // A token no record claims any more leaves its group; claims of withdrawn records still group.
    [Fact]
    public async Task Unclaimed_tokens_are_removed_and_withdrawn_claims_still_group()
    {
        await using var h = await CreateAsync();
        await h.ApplyAsync("npm", OsvFixtures.Record("GHSA-cccc-cccc-cccc", At(1), ["CVE-2026-0003", "SNYK-JS-1"]));
        await h.ApplyAsync("npm", OsvFixtures.Record("GHSA-cccc-cccc-cccc", At(2), ["CVE-2026-0003"], withdrawn: At(2)));
        await h.AssertInvariantsAsync();
        var group = await h.GroupOfAsync("GHSA-cccc-cccc-cccc");
        Assert.Equal(["CVE-2026-0003", "GHSA-cccc-cccc-cccc"], await h.MembersAsync(group.GroupId));
        Assert.True(group.Withdrawn);
    }

    // Classification and withdrawal use the active members, or all members when none is active.
    [Fact]
    public async Task Group_classification_and_withdrawal_use_active_members()
    {
        await using var h = await CreateAsync();
        await h.ApplyAsync("npm", OsvFixtures.Record("MAL-2026-1", At(1), ["GHSA-vvvv-vvvv-vvvv"], withdrawn: At(1)),
            OsvFixtures.Record("GHSA-vvvv-vvvv-vvvv", At(1)));
        var group = await h.GroupOfAsync("MAL-2026-1");
        Assert.Equal((AdvisoryClassification.Vulnerability, false, "GHSA-vvvv-vvvv-vvvv"), (group.Classification, group.Withdrawn, group.DisplayId));

        await h.ApplyAsync("npm", OsvFixtures.Record("GHSA-vvvv-vvvv-vvvv", At(2), withdrawn: At(2)));
        group = await h.GroupOfAsync("MAL-2026-1");
        Assert.Equal((AdvisoryClassification.Malware, true), (group.Classification, group.Withdrawn));

        // A record is malware by its MAL- prefix or by malicious-packages-origins.
        await h.ApplyAsync("npm", OsvFixtures.Record("GHSA-wwww-wwww-wwww", At(1), databaseSpecific: new() { ["malicious-packages-origins"] = new JsonArray() }));
        Assert.Equal(AdvisoryClassification.Malware, (await h.GroupOfAsync("GHSA-wwww-wwww-wwww")).Classification);
    }

    // Group severity: the highest v3 score over a higher publisher label, attributed to its record; a 0.0 score keeps the
    // publisher's HIGH beside the None rating; a v4-only record is NotCalculated with its vector stored.
    [Fact]
    public async Task Group_severity_picks_the_member_by_v3_score_then_label_and_names_it()
    {
        await using var h = await CreateAsync();
        await h.ApplyAsync("npm",
            OsvFixtures.Record("GHSA-ssss-ssss-ssss", At(1), ["CVE-2026-0010"], severity: OsvFixtures.Cvss("CVSS:3.1/AV:N/AC:L/PR:L/UI:N/S:U/C:H/I:N/A:N")),
            OsvFixtures.Record("PYSEC-2026-10", At(1), ["CVE-2026-0010"], databaseSpecific: new() { ["severity"] = "CRITICAL" }, ecosystem: "PyPI"),
            OsvFixtures.Record("GHSA-tttt-tttt-tttt", At(1), ["CVE-2026-0011"], databaseSpecific: new() { ["severity"] = "LOW" }),
            OsvFixtures.Record("GO-2026-11", At(1), ["CVE-2026-0011"], databaseSpecific: new() { ["severity"] = "HIGH" }, ecosystem: "Go"),
            OsvFixtures.Record("GHSA-uuuu-uuuu-uuuu", At(1), severity: OsvFixtures.Cvss("CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N")),
            OsvFixtures.Record("GO-2026-12", At(1)));
        var v3 = await h.GroupOfAsync("CVE-2026-0010");
        Assert.Equal((AdvisorySeverity.Medium, AdvisorySeverityBasis.CvssV3, 6.5m, CvssRating.Medium, "GHSA-ssss-ssss-ssss"),
            (v3.Severity, v3.SeverityBasis, v3.CvssV3Score!.Value, v3.CvssRating!.Value, v3.SeverityOsvId!));
        var label = await h.GroupOfAsync("CVE-2026-0011");
        Assert.Equal((AdvisorySeverity.High, AdvisorySeverityBasis.DatabaseLabel, DatabaseSeverity.High, "GO-2026-11"),
            (label.Severity, label.SeverityBasis, label.DatabaseSeverity!.Value, label.SeverityOsvId!));
        var v4 = await h.GroupOfAsync("GHSA-uuuu-uuuu-uuuu");
        Assert.Equal((AdvisorySeverity.NotCalculated, "GHSA-uuuu-uuuu-uuuu"), (v4.Severity, v4.SeverityOsvId!));
        var unknown = await h.GroupOfAsync("GO-2026-12");
        Assert.Equal((AdvisorySeverity.Unknown, AdvisorySeverityBasis.Absent, (string?)null), (unknown.Severity, unknown.SeverityBasis, unknown.SeverityOsvId));

        await using (var db = h.Db())
        await using (var job = await h.JobAsync())
        {
            await AdvisoryApply.ApplyAsync(db, h.Jobs.Operations, job.Run, new()
            {
                Feed = "npm",
                Fetched = [new() { Outcome = OsvRecords.Evaluate("GHSA-8hmm-4crw-vm2c", OsvFixtures.Recorded("GHSA-8hmm-4crw-vm2c")), ListingNanos = 0 }]
            }, Ct);
        }
        var zero = await h.GroupOfAsync("GHSA-8hmm-4crw-vm2c");
        Assert.Equal((AdvisorySeverity.None, 0.0m, CvssRating.None, DatabaseSeverity.High), (zero.Severity, zero.CvssV3Score!.Value, zero.CvssRating!.Value, zero.DatabaseSeverity!.Value));
        await using var check = h.Db();
        Assert.Equal("CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N",
            (await check.AdvisorySeverities.SingleAsync(x => x.OsvId == "GHSA-uuuu-uuuu-uuuu", Ct)).Score);
    }

    // Ranges keep their type and repository; events keep published order, including limit and last_affected; canonical names
    // and affected entries of other ecosystems are stored.
    [Fact]
    public async Task Ranges_events_and_package_identity_are_stored_as_published()
    {
        await using var h = await CreateAsync();
        var semver = OsvFixtures.Record("GHSA-rrrr-rrrr-rrrr", At(1), affected: new JsonArray(
            new JsonObject
            {
                ["package"] = new JsonObject { ["ecosystem"] = "NuGet", ["name"] = "Contoso.Lib" },
                ["ranges"] = new JsonArray(new JsonObject
                {
                    ["type"] = "SEMVER",
                    ["events"] = new JsonArray(new JsonObject { ["introduced"] = "0" }, new JsonObject { ["last_affected"] = "1.2.0" }, new JsonObject { ["limit"] = "2.0.0" })
                }),
                ["versions"] = new JsonArray("1.0.0", "1.2.0")
            },
            new JsonObject
            {
                ["ranges"] = new JsonArray(new JsonObject
                {
                    ["type"] = "GIT", ["repo"] = "https://example.test/repo.git",
                    ["events"] = new JsonArray(new JsonObject { ["introduced"] = "a1" }, new JsonObject { ["fixed"] = "b2" })
                })
            }));
        await using (var db = h.Db())
        await using (var job = await h.JobAsync())
            await AdvisoryApply.ApplyAsync(db, h.Jobs.Operations, job.Run, new()
            {
                Feed = "PyPI",
                Fetched =
                [
                    new() { Outcome = OsvRecords.Evaluate("PYSEC-2012-1", OsvFixtures.Recorded("PYSEC-2012-1")), ListingNanos = 0 },
                    new() { Outcome = OsvRecords.Evaluate("GHSA-rrrr-rrrr-rrrr", OsvFixtures.Bytes(semver)), ListingNanos = 0 }
                ]
            }, Ct);
        await using var check = h.Db();
        Assert.Equal([(AdvisoryRangeType.Git, "https://github.com/bbangert/beaker"), (AdvisoryRangeType.Ecosystem, null)],
            (await check.AdvisoryRanges.Where(x => x.OsvId == "PYSEC-2012-1").OrderBy(x => x.RangeOrdinal).ToArrayAsync(Ct)).Select(x => (x.Type, x.Repo)));
        Assert.Equal([(AdvisoryEventKind.Introduced, "0"), (AdvisoryEventKind.LastAffected, "1.2.0"), (AdvisoryEventKind.Limit, "2.0.0")],
            (await check.AdvisoryRangeEvents.Where(x => x.OsvId == "GHSA-rrrr-rrrr-rrrr" && x.AffectedOrdinal == 0).OrderBy(x => x.EventOrdinal).ToArrayAsync(Ct))
                .Select(x => (x.Kind, x.Value)));
        var affected = await check.AdvisoryAffected.Where(x => x.OsvId == "GHSA-rrrr-rrrr-rrrr").OrderBy(x => x.AffectedOrdinal).ToArrayAsync(Ct);
        Assert.Equal((DependencyEcosystem.Nuget, "Contoso.Lib", "contoso.lib"), (affected[0].Ecosystem!.Value, affected[0].Name!, affected[0].CanonicalName!));
        Assert.Equal(["1.0.0", "1.2.0"], affected[0].Versions);
        Assert.Equal((null, null), (affected[1].Name, affected[1].Ecosystem));
        Assert.Equal((AdvisoryRangeType.Git, "https://example.test/repo.git"),
            (await check.AdvisoryRanges.SingleAsync(x => x.OsvId == "GHSA-rrrr-rrrr-rrrr" && x.AffectedOrdinal == 1, Ct)) is var git ? (git.Type, git.Repo!) : default);
        Assert.Equal(82, (await check.AdvisoryAffected.SingleAsync(x => x.OsvId == "PYSEC-2012-1", Ct)).Versions.Length);
    }

    // Losing the lease before the commit rejects the batch.
    [Fact]
    public async Task A_lost_lease_rejects_the_batch()
    {
        await using var h = await CreateAsync();
        await using var job = await h.Jobs.HoldAsync(cancellationToken: Ct);
        await job.LoseAsync(Ct);
        await using var db = h.Db();
        await Assert.ThrowsAsync<LeaseLostException>(() => AdvisoryApply.ApplyAsync(db, h.Jobs.Operations, job.Run, new()
        {
            Feed = "npm", Fetched = [new() { Outcome = OsvRecords.Evaluate("GHSA-ffff-ffff-ffff", OsvFixtures.Bytes(OsvFixtures.Record("GHSA-ffff-ffff-ffff", At(1)))), ListingNanos = 0 }]
        }, Ct));
        await using var check = h.Db();
        Assert.Equal((0, 0, 0), (await check.AdvisoryRecords.CountAsync(Ct), await check.AdvisoryFeedEntries.CountAsync(Ct), await check.AdvisoryGroups.CountAsync(Ct)));
    }
}
