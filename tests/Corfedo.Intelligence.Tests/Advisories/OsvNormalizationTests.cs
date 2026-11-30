using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Advisories;

namespace Corfedo.Intelligence.Tests.Advisories;

public sealed class OsvNormalizationTests
{
    [Theory]
    [InlineData("1970-01-01T00:00:00Z", 0L)]
    [InlineData("1970-01-01T00:00:01.5Z", 1_500_000_000L)]
    [InlineData("2026-10-10T12:34:45.408161352Z", 1_791_635_685_408_161_352L)]
    [InlineData("2026-10-10T12:34:45.40816135Z", 1_791_635_685_408_161_350L)]
    [InlineData("2024-02-29T23:59:59.000000001Z", 1_709_251_199_000_000_001L)]
    [InlineData("1969-12-31T23:59:59.9Z", -100_000_000L)]
    public void Timestamps_parse_to_nanoseconds(string text, long expected)
    {
        Assert.True(OsvTimestamps.TryParse(text, out var nanos));
        Assert.Equal(expected, nanos);
    }

    [Theory]
    [InlineData("2026-10-10T12:34:45.4081613501Z")]
    [InlineData("2026-10-10T12:34:45+00:00")]
    [InlineData("2026-10-10T12:34:45.Z")]
    [InlineData("2026-10-10t12:34:45Z")]
    [InlineData("2026-10-10T12:34:45z")]
    [InlineData("2026-10-10 12:34:45Z")]
    [InlineData("2026-02-30T00:00:00Z")]
    [InlineData("2026-10-10T24:00:00Z")]
    [InlineData("2026-10-10T23:59:60Z")]
    [InlineData("2026-10-10T12:34Z")]
    [InlineData("2300-01-01T00:00:00Z")]
    [InlineData("")]
    public void Timestamps_outside_strict_RFC_3339_UTC_are_invalid(string text) => Assert.False(OsvTimestamps.TryParse(text, out _));

    // One instant rendered with different digit counts has one key; values within one microsecond stay distinct and ordered.
    [Fact]
    public void Keys_compare_instants_not_strings()
    {
        Assert.True(OsvTimestamps.TryParse("2026-10-10T12:34:45.4Z", out var a));
        Assert.True(OsvTimestamps.TryParse("2026-10-10T12:34:45.400000000Z", out var b));
        Assert.Equal(a, b);
        Assert.True(OsvTimestamps.TryParse("2026-10-10T12:34:45.408161350Z", out var first));
        Assert.True(OsvTimestamps.TryParse("2026-10-10T12:34:45.408161359Z", out var second));
        Assert.True(first < second);
        Assert.Equal(OsvTimestamps.ToDateTimeOffset(first), OsvTimestamps.ToDateTimeOffset(second));
        Assert.Equal(new DateTimeOffset(2026, 10, 10, 12, 34, 45, TimeSpan.Zero).AddTicks(4_081_610), OsvTimestamps.ToDateTimeOffset(first));
        Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(-10), OsvTimestamps.ToDateTimeOffset(-1));
    }

    // Base scores from the FIRST CVSS v3.1 and v3.0 specification examples, including scope changed, 0.0 and 10.0.
    [Theory]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:N/A:N", 75)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", 98)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:L/UI:N/S:C/C:L/I:L/A:N", 64)]
    [InlineData("CVSS:3.1/AV:N/AC:H/PR:N/UI:R/S:U/C:L/I:N/A:N", 31)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:L/UI:N/S:C/C:H/I:H/A:H", 99)]
    [InlineData("CVSS:3.1/AV:L/AC:L/PR:H/UI:N/S:U/C:L/I:L/A:L", 42)]
    [InlineData("CVSS:3.1/AV:N/AC:H/PR:N/UI:N/S:C/C:N/I:H/A:N", 68)]
    [InlineData("CVSS:3.1/AV:P/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", 68)]
    [InlineData("CVSS:3.1/AV:A/AC:L/PR:N/UI:N/S:C/C:H/I:N/A:H", 93)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:L/UI:R/S:C/C:H/I:H/A:H", 90)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:R/S:C/C:L/I:L/A:N", 61)]
    [InlineData("CVSS:3.1/AV:L/AC:L/PR:H/UI:N/S:C/C:H/I:H/A:H", 82)]
    [InlineData("CVSS:3.1/AV:P/AC:L/PR:N/UI:N/S:C/C:H/I:H/A:H", 76)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:C/C:H/I:H/A:H", 100)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:N/I:N/A:N", 0)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:C/C:N/I:N/A:N", 0)]
    [InlineData("CVSS:3.0/AV:N/AC:L/PR:N/UI:R/S:C/C:L/I:L/A:N", 61)]
    [InlineData("CVSS:3.0/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:N/A:N", 75)]
    [InlineData("CVSS:3.0/AV:N/AC:H/PR:N/UI:N/S:U/C:H/I:H/A:H", 81)]
    [InlineData("CVSS:3.0/AV:L/AC:L/PR:N/UI:R/S:U/C:H/I:H/A:H", 78)]
    // Metric order is free; temporal and environmental metrics do not change the base score.
    [InlineData("CVSS:3.1/AC:L/AV:N/A:H/C:H/I:H/PR:L/S:C/UI:N", 99)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H/E:P/RL:O/RC:C/MAV:L", 98)]
    public void CVSS_v3_base_scores_match_the_specification(string vector, int tenths) => Assert.Equal(tenths, CvssV3.BaseScoreTenths(vector));

    [Theory]
    [InlineData("CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N")]
    [InlineData("AV:N/AC:L/Au:N/C:P/I:P/A:P")]
    [InlineData("CVSS:3.2/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H")]
    [InlineData("CVSS:3.1/AV:N/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")]
    [InlineData("CVSS:3.1/AV:X/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H/E:Z")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H/ZZ:N")]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H/")]
    public void Vectors_that_are_not_valid_CVSS_v3_have_no_score(string vector) => Assert.Null(CvssV3.BaseScoreTenths(vector));

    [Fact]
    public void Ratings_follow_the_qualitative_scale_with_None_for_zero()
    {
        Assert.Equal([CvssRating.None, CvssRating.Low, CvssRating.Low, CvssRating.Medium, CvssRating.Medium, CvssRating.High, CvssRating.High,
            CvssRating.Critical, CvssRating.Critical], new[] { 0, 1, 39, 40, 69, 70, 89, 90, 100 }.Select(CvssV3.Rating));
    }

    [Fact]
    public void Recorded_records_normalize_with_their_source_severity_classification_and_ranges()
    {
        var rustsec = Stored("RUSTSEC-2016-0001");
        Assert.Equal((AdvisorySource.Rustsec, AdvisoryLicence.Cc010), (rustsec.Record.Source, AdvisoryCatalogue.LicenceOf(rustsec.Record.Source)));
        Assert.Equal((8.1m, CvssRating.High, AdvisorySeverity.High, AdvisorySeverityBasis.CvssV3, "CVSS:3.0/AV:N/AC:H/PR:N/UI:N/S:U/C:H/I:H/A:H"),
            (rustsec.Record.CvssV3Score!.Value, rustsec.Record.CvssRating!.Value, rustsec.Record.Severity, rustsec.Record.SeverityBasis, rustsec.Record.CvssV3Vector!));
        Assert.Equal(["CVE-2016-10931", "GHSA-34p9-f4q3-c4r7"], rustsec.Aliases);
        Assert.Equal(AdvisoryClassification.Vulnerability, rustsec.Record.Classification);
        Assert.True(OsvTimestamps.TryParse("2026-02-04T04:25:11.291505Z", out var modified));
        Assert.Equal(modified, rustsec.Record.ModifiedNanos);
        Assert.Equal((DependencyEcosystem.Cargo, "openssl", "openssl"), (rustsec.Affected[0].Ecosystem!.Value, rustsec.Affected[0].Name!, rustsec.Affected[0].CanonicalName!));
        Assert.Equal([(AdvisoryEventKind.Introduced, "0.0.0-0"), (AdvisoryEventKind.Fixed, "0.9.0")], rustsec.Events.Select(x => (x.Kind, x.Value)));

        Assert.NotNull(Stored("RUSTSEC-2019-0031").Record.Withdrawn);

        // Severity given only on the affected entry.
        var hsec = Stored("HSEC-2023-0001");
        Assert.Equal((6.5m, AdvisorySeverity.Medium), (hsec.Record.CvssV3Score!.Value, hsec.Record.Severity));
        Assert.Equal(0, Assert.Single(hsec.Severities).AffectedOrdinal);

        var gsd = Stored("GSD-2022-1000008");
        Assert.Equal((AdvisorySource.Gsd, AdvisoryLicence.Cc010, AdvisorySeverity.Unknown, AdvisorySeverityBasis.Absent),
            (gsd.Record.Source, AdvisoryCatalogue.LicenceOf(gsd.Record.Source), gsd.Record.Severity, gsd.Record.SeverityBasis));
        Assert.Empty(gsd.Ranges);

        var mal = Stored("MAL-2022-1");
        Assert.Equal((AdvisorySource.Mal, AdvisoryLicence.Apache20, AdvisoryClassification.Malware),
            (mal.Record.Source, AdvisoryCatalogue.LicenceOf(mal.Record.Source), mal.Record.Classification));
        var originalDetails = JsonNode.Parse(OsvFixtures.Recorded("MAL-2022-1"))!["details"]!.GetValue<string>();
        Assert.Equal(originalDetails[originalDetails.IndexOf("## Source:", StringComparison.Ordinal)..], mal.Record.Details);

        // An ecosystem suffix (here a registry URL) is kept beside the mapped ecosystem.
        var suffixed = Assert.IsType<NormalizedAdvisory>(OsvRecords.Evaluate("GHSA-sffx-sffx-sffx", OsvFixtures.Bytes(OsvFixtures.Record(
            "GHSA-sffx-sffx-sffx", "2026-01-01T00:00:00Z", ecosystem: "Packagist:https://packages.drupal.org/8", package: "drupal/Permissions_By_Term")))
            .Advisory);
        Assert.Equal(("Packagist:https://packages.drupal.org/8", "https://packages.drupal.org/8", DependencyEcosystem.Packagist, "drupal/permissions_by_term"),
            (suffixed.Affected[0].OsvEcosystem!, suffixed.Affected[0].EcosystemSuffix!, suffixed.Affected[0].Ecosystem!.Value, suffixed.Affected[0].CanonicalName!));

        // A 0.0 vector rates None and keeps the publisher's HIGH beside it; the v4 vector is stored, not scored.
        var zero = Stored("GHSA-8hmm-4crw-vm2c");
        Assert.Equal((0.0m, CvssRating.None, DatabaseSeverity.High, AdvisorySeverity.None, AdvisorySeverityBasis.CvssV3),
            (zero.Record.CvssV3Score!.Value, zero.Record.CvssRating!.Value, zero.Record.DatabaseSeverity!.Value, zero.Record.Severity, zero.Record.SeverityBasis));
        Assert.Equal([AdvisorySeverityType.CvssV3, AdvisorySeverityType.CvssV4], zero.Severities.Select(x => x.Type));

        var nuget = Stored("GHSA-227r-jm2g-7cp4");
        Assert.Equal(DatabaseSeverity.Medium, nuget.Record.DatabaseSeverity);
        Assert.Equal([("Steeltoe.Management.Endpoint", "steeltoe.management.endpoint"), ("Steeltoe.Management.EndpointBase", "steeltoe.management.endpointbase")],
            nuget.Affected.Select(x => (x.Name!, x.CanonicalName!)));
        Assert.Equal(["CWE-269", "CWE-285"], nuget.Cwes.Select(x => x.CweId));
        Assert.Equal(48, nuget.Affected[1].Versions.Length);

        var pysec = Stored("PYSEC-2012-1");
        Assert.Equal([(AdvisoryRangeType.Git, "https://github.com/bbangert/beaker"), (AdvisoryRangeType.Ecosystem, null)],
            pysec.Ranges.Select(x => (x.Type, x.Repo)));
        Assert.Equal([(0, 0), (0, 1), (1, 0), (1, 1)], pysec.Events.Select(x => (x.RangeOrdinal, x.EventOrdinal)));

        Assert.Equal(AdvisorySeverity.Unknown, Stored("GO-2020-0001").Record.Severity);
    }

    [Theory]
    [InlineData("\n---\n_-= Per source details. Do not edit below this line.=-_\n\n## Source: vendor (abc123)\nDescription\n", "## Source: vendor (abc123)\nDescription\n")]
    [InlineData("\r\n---\r\n_-= Per source details. Do not edit below this line.=-_\r\n\r\n## Source: vendor (abc123)\r\nDescription\r\n", "## Source: vendor (abc123)\r\nDescription\r\n")]
    [InlineData("-= Per source details. Do not edit below this line.=-\n\nDescription", "Description")]
    [InlineData(" \t_-= Per source details. Do not edit below this line.=-_ \t\nDescription", "Description")]
    [InlineData("Introduction\n\n---\n_-= Per source details. Do not edit below this line.=-_\n\n## Source: one (abc123)\nFirst\n\n## Source: two (def456)\nSecond", "Introduction\n\n\n## Source: one (abc123)\nFirst\n\n## Source: two (def456)\nSecond")]
    [InlineData("_-= Per source details. Do not edit below this line.=-_", "")]
    [InlineData("\n---\n_-= Per source details. Do not edit below this line.=-_\n\n    code\n", "    code\n")]
    [InlineData("\n \t\r\n    code\n", "    code\n")]
    [InlineData("\n\nDescription\n\n---\nMore\n", "Description\n\n---\nMore\n")]
    [InlineData("\n\t\r\n ", "")]
    [InlineData("", "")]
    [InlineData(null, null)]
    [InlineData("    code\n", "    code\n")]
    [InlineData("Text mentioning -= Per source details. Do not edit below this line.=- inline", "Text mentioning -= Per source details. Do not edit below this line.=- inline")]
    public void Details_remove_source_editing_notices_and_leading_blank_lines_preserving_Markdown(string? details, string? expected)
    {
        var record = OsvFixtures.Record("MAL-2026-1", "2026-01-01T00:00:00Z");
        record["details"] = details;
        Assert.Equal(expected, Normalize(record).Record.Details);
    }

    [Fact]
    public void Record_severity_prefers_the_highest_v3_score_then_the_label_then_NotCalculated()
    {
        var highest = Normalize(OsvFixtures.Record("GHSA-aaaa-aaaa-aaaa", "2026-01-01T00:00:00Z", severity: OsvFixtures.Cvss(
            "CVSS:3.1/AV:N/AC:H/PR:N/UI:R/S:U/C:L/I:N/A:N", "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")));
        Assert.Equal((9.8m, "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H"), (highest.Record.CvssV3Score!.Value, highest.Record.CvssV3Vector!));

        var label = Normalize(OsvFixtures.Record("GHSA-bbbb-bbbb-bbbb", "2026-01-01T00:00:00Z", databaseSpecific: new() { ["severity"] = "MODERATE" }));
        Assert.Equal((AdvisorySeverity.Medium, AdvisorySeverityBasis.DatabaseLabel), (label.Record.Severity, label.Record.SeverityBasis));

        var v4 = Normalize(OsvFixtures.Record("GHSA-cccc-cccc-cccc", "2026-01-01T00:00:00Z",
            severity: OsvFixtures.Cvss("CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N")));
        Assert.Equal((AdvisorySeverity.NotCalculated, AdvisorySeverityBasis.NotCalculated, null), (v4.Record.Severity, v4.Record.SeverityBasis, v4.Record.CvssV3Score));
        Assert.Equal("CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N", Assert.Single(v4.Severities).Score);

        // A label beside a v4 vector is the publisher's severity.
        var v4Label = Normalize(OsvFixtures.Record("GHSA-dddd-dddd-dddd", "2026-01-01T00:00:00Z",
            severity: OsvFixtures.Cvss("CVSS:4.0/AV:N/AC:L/AT:N/PR:N/UI:N/VC:H/VI:H/VA:H/SC:N/SI:N/SA:N"), databaseSpecific: new() { ["severity"] = "CRITICAL" }));
        Assert.Equal(AdvisorySeverity.Critical, v4Label.Record.Severity);

        var origins = Normalize(OsvFixtures.Record("GHSA-eeee-eeee-eeee", "2026-01-01T00:00:00Z",
            databaseSpecific: new() { ["malicious-packages-origins"] = new JsonArray() }));
        Assert.Equal(AdvisoryClassification.Malware, origins.Record.Classification);
    }

    [Fact]
    public void Licence_table_covers_every_stored_source_and_other_prefixes_are_excluded()
    {
        Assert.Equal([AdvisoryLicence.CcBy40, AdvisoryLicence.CcBy40, AdvisoryLicence.CcBy40, AdvisoryLicence.CcBy40, AdvisoryLicence.CcBy40,
            AdvisoryLicence.CcBy40, AdvisoryLicence.Cc010, AdvisoryLicence.Cc010, AdvisoryLicence.Cc010, AdvisoryLicence.Apache20],
            Enum.GetValues<AdvisorySource>().Select(AdvisoryCatalogue.LicenceOf));
        Assert.Equal([AdvisorySource.Ghsa, AdvisorySource.Pysec, AdvisorySource.Go, AdvisorySource.Psf, AdvisorySource.Osv, AdvisorySource.Eef,
            AdvisorySource.Rustsec, AdvisorySource.Hsec, AdvisorySource.Gsd, AdvisorySource.Mal],
            new[] { "GHSA-x", "PYSEC-2020-1", "GO-2020-1", "PSF-2023-1", "OSV-2020-1", "EEF-CVE-2020-1", "RUSTSEC-2020-1", "HSEC-2023-1",
                "GSD-2021-1", "MAL-2022-1" }.Select(x => AdvisoryCatalogue.SourceOf(x)!.Value));
        foreach (var id in new[] { "UBUNTU-CVE-2024-1", "USN-1-1", "DRUPAL-CORE-2024-001", "CVE-2024-1", "DSA-1-1", "ghsa-x", "GHSA", "SNYK-JS-1" })
        {
            var outcome = OsvRecords.Evaluate(id, OsvFixtures.Bytes(OsvFixtures.Record(id, "2026-01-01T00:00:00Z")));
            Assert.Equal((AdvisoryFeedOutcome.Excluded, OsvRecords.UnlicensedSource, null), (outcome.Outcome, outcome.Code, outcome.Advisory));
        }
    }

    [Theory]
    [InlineData("PyPI", "Foo.Bar__Baz", DependencyEcosystem.Pypi, "foo-bar-baz")]
    [InlineData("PyPI", "-._x", DependencyEcosystem.Pypi, "-x")]
    [InlineData("NuGet", "Newtonsoft.Json", DependencyEcosystem.Nuget, "newtonsoft.json")]
    [InlineData("Packagist", "Symfony/HTTP-Kernel", DependencyEcosystem.Packagist, "symfony/http-kernel")]
    [InlineData("crates.io", "Serde_JSON", DependencyEcosystem.Cargo, "serde-json")]
    [InlineData("npm", "JSONStream", DependencyEcosystem.Npm, "JSONStream")]
    [InlineData("Go", "github.com/Masterminds/semver", DependencyEcosystem.Go, "github.com/Masterminds/semver")]
    [InlineData("Maven", "org.Example:Lib", DependencyEcosystem.Maven, "org.Example:Lib")]
    [InlineData("RubyGems", "Rack", DependencyEcosystem.Rubygems, "Rack")]
    [InlineData("Pub", "Http", DependencyEcosystem.Pub, "Http")]
    [InlineData("Hex", "Plug", DependencyEcosystem.Hex, "Plug")]
    [InlineData("Hackage", "Aeson", DependencyEcosystem.Hackage, "Aeson")]
    [InlineData("GitHub Actions", "Azure/setup-kubectl", DependencyEcosystem.GithubActions, "azure/setup-kubectl")]
    [InlineData("GitHub Actions", "Super-Linter/super-linter/Slim", DependencyEcosystem.GithubActions, "super-linter/super-linter/Slim")]
    [InlineData("GitHub Actions", "https://github.com/pytorch/pytorch/.github/actions/x", DependencyEcosystem.GithubActions, "https://github.com/pytorch/pytorch/.github/actions/x")]
    public void Canonical_names_follow_each_ecosystem(string osvEcosystem, string name, DependencyEcosystem ecosystem, string canonical)
    {
        var record = Normalize(OsvFixtures.Record("GHSA-ffff-ffff-ffff", "2026-01-01T00:00:00Z", ecosystem: osvEcosystem, package: name));
        var affected = Assert.Single(record.Affected);
        Assert.Equal((osvEcosystem, (string?)null, ecosystem, name, canonical), (affected.OsvEcosystem!, affected.EcosystemSuffix, affected.Ecosystem!.Value, affected.Name!, affected.CanonicalName!));
    }

    [Fact]
    public void Ecosystem_strings_split_at_the_first_colon_and_unmapped_ecosystems_have_no_key()
    {
        Assert.Equal((DependencyEcosystem.Maven, "https://repo.example/maven2:x"), AdvisoryCatalogue.MapEcosystem("Maven:https://repo.example/maven2:x"));
        Assert.Equal((null, null), AdvisoryCatalogue.MapEcosystem("SwiftURL"));
        Assert.Equal((null, "9"), AdvisoryCatalogue.MapEcosystem("Debian:9"));
        var unmapped = Assert.Single(Normalize(OsvFixtures.Record("GHSA-gggg-gggg-gggg", "2026-01-01T00:00:00Z", ecosystem: "SwiftURL", package: "x")).Affected);
        Assert.Equal(("SwiftURL", null, null), (unmapped.OsvEcosystem!, unmapped.Ecosystem, unmapped.CanonicalName));
        Assert.Equal(12, AdvisoryCatalogue.Feeds.Count);
        Assert.Equal("GitHub%20Actions", Uri.EscapeDataString(AdvisoryCatalogue.Feeds.Keys.Single(x => x.Contains(' '))));
    }

    [Fact]
    public void Records_are_rejected_for_invalid_JSON_mismatched_IDs_schema_majors_bounds_and_unstorable_text()
    {
        const string id = "GHSA-hhhh-hhhh-hhhh";
        JsonObject Valid() => OsvFixtures.Record(id, "2026-01-01T00:00:00Z");
        string? Code(JsonObject record) => OsvRecords.Evaluate(id, OsvFixtures.Bytes(record)).Code;

        Assert.Equal(OsvRecords.InvalidRecord, OsvRecords.Evaluate(id, "{\"id\":"u8).Code);
        Assert.Equal(OsvRecords.InvalidRecord, OsvRecords.Evaluate(id, [0xFF, 0xFE]).Code);
        Assert.Equal(OsvRecords.IdMismatch, OsvRecords.Evaluate("GHSA-other", OsvFixtures.Bytes(Valid())).Code);
        var schema = Valid(); schema["schema_version"] = "2.0.0";
        Assert.Equal(OsvRecords.UnsupportedSchema, Code(schema));
        var summary = Valid(); summary["summary"] = new string('s', OsvRecords.MaximumSummaryLength + 1);
        Assert.Equal(OsvRecords.RecordBound, Code(summary));
        var alias = Valid(); alias["aliases"] = new JsonArray(new string('A', OsvRecords.MaximumIdLength + 1));
        Assert.Equal(OsvRecords.RecordBound, Code(alias));
        var references = Valid(); references["references"] = new JsonArray([.. Enumerable.Range(0, OsvRecords.MaximumReferences + 1)
            .Select(x => (JsonNode)new JsonObject { ["type"] = "WEB", ["url"] = $"https://example.test/{x}" })]);
        Assert.Equal(OsvRecords.RecordBound, Code(references));
        var nul = Valid(); nul["details"] = "a\u0000b";
        Assert.Equal(OsvRecords.InvalidRecord, Code(nul));
        Assert.Equal(OsvRecords.InvalidRecord, OsvRecords.Evaluate(id, Encoding.UTF8.GetBytes(Valid().ToJsonString().Replace("Details of", "\\ud800 of", StringComparison.Ordinal))).Code);
        var modified = Valid(); modified["modified"] = "2026-01-01T00:00:00+01:00";
        Assert.Equal(OsvRecords.InvalidRecord, Code(modified));
        var gitWithoutRepo = Valid(); gitWithoutRepo["affected"]![0]!["ranges"]![0]!["type"] = "GIT";
        Assert.Equal(OsvRecords.InvalidRecord, Code(gitWithoutRepo));
        var twoKinds = Valid(); twoKinds["affected"]![0]!["ranges"]![0]!["events"]![0]!["fixed"] = "2";
        Assert.Equal(OsvRecords.InvalidRecord, Code(twoKinds));
        Assert.Equal(OsvRecords.RecordBound, OsvRecords.Evaluate(id, new byte[OsvRecords.MaximumRecordBytes + 1]).Code);

        // Unknown fields from newer schema minor versions are ignored; a missing schema version is version 1.
        var newer = Valid(); newer["schema_version"] = "1.99.0"; newer["future_field"] = new JsonObject { ["x"] = 1 }; newer.Remove("published");
        Assert.Equal(AdvisoryFeedOutcome.Applied, OsvRecords.Evaluate(id, OsvFixtures.Bytes(newer)).Outcome);
        var unversioned = Valid(); unversioned.Remove("schema_version");
        Assert.Equal(AdvisoryFeedOutcome.Applied, OsvRecords.Evaluate(id, OsvFixtures.Bytes(unversioned)).Outcome);
    }

    [Fact]
    public void Unknown_reference_and_severity_types_keep_their_values()
    {
        var record = OsvFixtures.Record("GHSA-iiii-iiii-iiii", "2026-01-01T00:00:00Z", severity: new JsonArray(new JsonObject { ["type"] = "VENDOR", ["score"] = "9/10" }));
        record["references"] = new JsonArray(new JsonObject { ["type"] = "NEWTYPE", ["url"] = "https://example.test/x" });
        var advisory = Normalize(record);
        Assert.Equal((AdvisoryReferenceType.Other, "https://example.test/x"), (advisory.References[0].Type, advisory.References[0].Url));
        Assert.Equal((AdvisorySeverityType.Other, "VENDOR", "9/10"), (advisory.Severities[0].Type, advisory.Severities[0].TypeText!, advisory.Severities[0].Score));
        Assert.Equal(AdvisorySeverity.NotCalculated, advisory.Record.Severity);
    }

    private static NormalizedAdvisory Stored(string id) => Assert.IsType<NormalizedAdvisory>(OsvRecords.Evaluate(id, OsvFixtures.Recorded(id)).Advisory);
    private static NormalizedAdvisory Normalize(JsonObject record) =>
        Assert.IsType<NormalizedAdvisory>(OsvRecords.Evaluate(record["id"]!.GetValue<string>(), OsvFixtures.Bytes(record)).Advisory);
}
