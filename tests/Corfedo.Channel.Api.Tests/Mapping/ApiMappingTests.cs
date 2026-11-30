using System.Text.Json;
using Corfedo.Contracts.Execution;
using App = Corfedo.Contracts.Search;
using Dep = Corfedo.Contracts.Dependencies;
using Vul = Corfedo.Contracts.Vulnerabilities;

namespace Corfedo.Channel.Api.Tests.Mapping;

[Trait("Category", "Unit")]
public sealed class ApiMappingTests
{
    [Theory]
    [InlineData("0")] [InlineData("9223372036854775807")] [InlineData("-9223372036854775808")]
    public void Signed_decimals_preserve_all_bits(string value) =>
        Assert.Equal(value, ApiMapping.ToPublic(ApiMapping.ToApplication(new RepositoryIdSelector { RepositoryId = value })).RepositoryId);

    [Theory]
    [InlineData("01")] [InlineData("+1")] [InlineData("-0")] [InlineData(" 1")]
    [InlineData("1e3")] [InlineData("9223372036854775808")] [InlineData("1.0")]
    public void Noncanonical_or_overflowing_numbers_fail(string value) => Assert.Equal(FailureCode.InvalidArgument,
        Assert.Throws<OperationFailure>(() => ApiMapping.ToApplication(new RepositoryIdSelector { RepositoryId = value })).Code);

    [Fact]
    public void Unsigned_bounds_ranges_and_binary_file_bytes_are_exact()
    {
        var input = new ReadCodeFile { Repository = "github.com/owner/repo", Path = "src/a.cs", Revision = "0123456789abcdef",
            Bytes = new() { Start = "0", End = "18446744073709551615" } };
        var mapped = ApiMapping.ToApplication(input);
        Assert.Equal(("github.com/owner/repo", "src/a.cs", "0123456789abcdef"), (mapped.File.Repository, mapped.File.Path, mapped.File.Revision));
        Assert.Equal(ulong.MaxValue, mapped.Bytes!.End); Assert.Null(mapped.Lines);
        Assert.Equal(new App.CodeLineSelection { Start = 2 }, ApiMapping.ToApplication(input with { Bytes = null, Lines = new() { Start = 2 } }).Lines);
        var response = ApiMapping.ToPublic(new App.ReadCodeFileResponse { RepositoryId = 1, Repository = mapped.File.Repository!, Path = mapped.File.Path, Revision = new string('a', 40),
            Status = App.CodeReadStatus.Found, Content = [0, 255, 128], Bytes = mapped.Bytes, FileSizeBytes = ulong.MaxValue,
            Lines = new() { Start = 2, End = 3 }, LineCount = 4, LastLinePartial = true });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response, ApiJson.Options));
        Assert.Equal(("github.com/owner/repo", "src/a.cs", new string('a', 40)), (json.RootElement.GetProperty("repository").GetString(),
            json.RootElement.GetProperty("path").GetString(), json.RootElement.GetProperty("revision").GetString()));
        Assert.Equal("18446744073709551615", json.RootElement.GetProperty("fileSizeBytes").GetString());
        Assert.Equal("18446744073709551615", json.RootElement.GetProperty("bytes").GetProperty("end").GetString());
        Assert.Equal("found", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(new byte[] { 0, 255, 128 }, json.RootElement.GetProperty("content").GetBytesFromBase64());
        Assert.Equal((2, 3, 4), (json.RootElement.GetProperty("lines").GetProperty("start").GetInt32(), json.RootElement.GetProperty("lines").GetProperty("end").GetInt32(),
            json.RootElement.GetProperty("lineCount").GetInt32()));
        Assert.True(json.RootElement.GetProperty("lastLinePartial").GetBoolean());
    }

    // Stale reads report the serving revision; unknown and ambiguous repositories are errors, not statuses.
    [Fact]
    public void Stale_results_carry_the_current_revision_and_no_content()
    {
        var response = ApiMapping.ToPublic(new App.ReadCodeFileResponse { RepositoryId = 1, Repository = "github.com/owner/repo", Path = "src/a.cs", Status = App.CodeReadStatus.Stale,
            CurrentRevision = new string('b', 40) });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response, ApiJson.Options));
        Assert.Equal("stale", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(new string('b', 40), json.RootElement.GetProperty("currentRevision").GetString());
        Assert.Empty(json.RootElement.GetProperty("content").GetBytesFromBase64());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Query\":\"a\"}")]
    [InlineData("{\"query\":\"a\",\"tenantId\":\"forged\"}")]
    [InlineData("{\"query\":\"a\",\"options\":null}")]
    [InlineData("{\"query\":\"a\",\"query\":\"b\"}")]
    [InlineData("{\"query\":\"a\",\"options\":{\"maximumWorkUnits\":1}}")]
    [InlineData("{\"query\":\"a\",\"options\":{\"includeFacets\":true}}")]
    public void Strict_input_rejects_unknown_fields_nulls_and_numeric_strings(string json) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<SearchCode>(json, ApiJson.Options));

    [Theory]
    [InlineData("{\"query\":{\"kind\":\"text\",\"text\":\"a\"}}")]
    [InlineData("{\"query\":\"a\",\"options\":{\"resultType\":\"fileMatch\"}}")]
    [InlineData("{\"query\":\"a\",\"mode\":\"regex\"}")]
    [InlineData("{\"query\":null}")]
    [InlineData("{\"query\":\"a\",\"history\":1}")]
    public void Search_input_accepts_only_free_text_and_its_own_options(string json) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<SearchCode>(json, ApiJson.Options));

    [Fact]
    public void Search_maps_its_parameters()
    {
        var search = ApiMapping.ToApplication(JsonSerializer.Deserialize<SearchCode>(
            "{\"query\":\"code that parses repo:corfedo\",\"options\":{\"pageSize\":5,\"maximumWorkUnits\":\"18446744073709551615\"},\"continuation\":\"c\"}",
            ApiJson.Options)!);
        Assert.Equal("code that parses repo:corfedo", search.Query); Assert.Null(search.Scope);
        Assert.Equal(5, search.Options.PageSize); Assert.Equal(ulong.MaxValue, search.Options.MaximumWorkUnits); Assert.Equal("c", search.Continuation);
        Assert.Equal(Corfedo.Contracts.Search.SearchHistoryRecording.Disabled, search.History);
    }

    [Fact]
    public void File_hits_carry_their_address()
    {
        var source = new App.CodeSourceRevision { Repository = "github.com/owner/repo", RepositoryId = 9007199254740993L, Revision = new string('c', 40) };
        var page = ApiMapping.ToPublic(new App.CodeSearchPage { Status = App.CodeSearchStatus.Complete, Results = [
            new App.CodeFileSearchResult { Source = source, Path = "src/parse/a.cs", Language = "csharp" },
            new App.CodeFileSearchResult { Source = source, Path = "b.cs", Language = "csharp", ContentMatch = new() }] });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(page, ApiJson.Options));
        var results = json.RootElement.GetProperty("results");
        Assert.Equal(("file", "github.com/owner/repo", "9007199254740993", "src/parse/a.cs", new string('c', 40)), (results[0].GetProperty("kind").GetString(),
            results[0].GetProperty("repository").GetString(), results[0].GetProperty("repositoryId").GetString(), results[0].GetProperty("path").GetString(),
            results[0].GetProperty("revision").GetString()));
        Assert.False(results[0].TryGetProperty("file", out _));
        Assert.False(results[0].TryGetProperty("contentMatch", out _));
        Assert.True(results[1].TryGetProperty("contentMatch", out _));
    }

    // A symbol page's declaration totals carry decimal counts and repository IDs; other pages have none.
    [Fact]
    public void Symbol_pages_carry_their_declaration_totals()
    {
        var page = ApiMapping.ToPublic(new App.CodeSearchPage { Status = App.CodeSearchStatus.Complete, ResultType = App.CodeResultType.Symbol,
            DeclarationTotals = new() { Declarations = 18446744073709551615UL, Complete = false,
                Repositories = [new() { RepositoryId = 9007199254740993L, Repository = "github.com/owner/repo", Declarations = 18446744073709551615UL }],
                Languages = [new() { Language = "rust", Declarations = 18446744073709551615UL }] } });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(page, ApiJson.Options));
        var totals = json.RootElement.GetProperty("declarationTotals");
        Assert.Equal(("18446744073709551615", false), (totals.GetProperty("declarations").GetString(), totals.GetProperty("complete").GetBoolean()));
        var repository = Assert.Single(totals.GetProperty("repositories").EnumerateArray());
        Assert.Equal(("9007199254740993", "github.com/owner/repo", "18446744073709551615"), (repository.GetProperty("repositoryId").GetString(),
            repository.GetProperty("repository").GetString(), repository.GetProperty("declarations").GetString()));
        var language = Assert.Single(totals.GetProperty("languages").EnumerateArray());
        Assert.Equal(("rust", "18446744073709551615"), (language.GetProperty("language").GetString(), language.GetProperty("declarations").GetString()));
        Assert.Null(ApiMapping.ToPublic(new App.CodeSearchPage { Status = App.CodeSearchStatus.Complete }).DeclarationTotals);
    }

    [Fact]
    public void Repository_table_carries_the_versions_behind_depends_on_matches()
    {
        var page = ApiMapping.ToPublic(new App.CodeSearchPage { Status = App.CodeSearchStatus.Complete, ResultType = App.CodeResultType.Repository,
            Results = [new App.CodeRepositorySearchResult { RepositoryId = 9007199254740993L, Repository = "github.com/owner/repo" }],
            RepositoryTable = [new() { RepositoryId = 9007199254740993L, Repository = "github.com/owner/repo", Host = "github.com", Provider = "GitHub", Owner = "owner",
                Name = "repo", Dependencies = [new() { Value = "npm/lodash", Package = "lodash", Declared = ["^4.17.0"] }] }] });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(page, ApiJson.Options));
        var row = Assert.Single(json.RootElement.GetProperty("repositoryTable").EnumerateArray());
        Assert.Equal(("9007199254740993", "github.com/owner/repo"), (row.GetProperty("repositoryId").GetString(), row.GetProperty("repository").GetString()));
        var dependency = Assert.Single(row.GetProperty("dependencies").EnumerateArray());
        Assert.Equal(("npm/lodash", "lodash", "^4.17.0"), (dependency.GetProperty("value").GetString(), dependency.GetProperty("package").GetString(),
            Assert.Single(dependency.GetProperty("declared").EnumerateArray()).GetString()));
    }

    [Fact]
    public void Built_in_enum_converter_accepts_known_casing_and_writes_camel_case()
    {
        var value = JsonSerializer.Deserialize<CodeResultType>("\"PATH\"", ApiJson.Options);
        Assert.Equal(CodeResultType.Path, value);
        Assert.Equal("\"path\"", JsonSerializer.Serialize(value, ApiJson.Options));
    }

    [Fact]
    public void Omitted_scope_empty_scope_and_explicit_null_keep_their_meanings()
    {
        Assert.Null(ApiMapping.ToApplication(new SearchCode { Query = "a" }).Scope);
        Assert.Null(ApiMapping.ToApplication(new SearchCode { Query = "a", Scope = new() }).Scope!.Repositories);
        Assert.Empty(ApiMapping.ToApplication(new SearchCode { Query = "a", Scope = new() { Repositories = [] } }).Scope!.Repositories!);
        var explicitNull = JsonSerializer.Deserialize<SearchCode>("{\"query\":\"a\",\"scope\":null}", ApiJson.Options)!;
        Assert.Null(ApiMapping.ToApplication(explicitNull).Scope);
        Assert.Equal(Corfedo.Contracts.Search.SearchHistoryRecording.Disabled, ApiMapping.ToApplication(explicitNull).History);
    }

    // Search diagnostics are a browser-only field: the public API neither requests them nor returns them.
    [Theory]
    [InlineData("{\"query\":\"a\",\"options\":{\"includeDiagnostics\":true}}")]
    [InlineData("{\"query\":\"a\",\"includeDiagnostics\":true}")]
    public void Search_input_has_no_diagnostics_flag(string json) =>
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<SearchCode>(json, ApiJson.Options));

    [Fact]
    public void Pages_never_carry_search_diagnostics()
    {
        var result = ApiMapping.ToPublic(new App.CodeSearchPage { Status = App.CodeSearchStatus.Complete,
            Execution = new() { WorkUnits = 4, ArtifactsExamined = 3, RetainedResults = 2 }, Diagnostics = Diagnostics() });
        var json = JsonSerializer.Serialize(result, ApiJson.Options);
        Assert.DoesNotContain("diagnostics", json, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("node-a", json);
    }

    internal static App.SearchDiagnostics Diagnostics() => new()
    {
        Phases = new() { PrepareUs = 1, ExecuteUs = 2, CompleteUs = 3, TotalUs = 6 },
        Groups = [new() { Index = 0, Repositories = 1, Attempts = [new() { NodeId = "node-a", Outcome = App.SearchAttemptOutcome.Ok, LeaseUs = 1,
            GatewayQueueUs = 1, CallUs = 2, EngineQueueUs = 1, EngineComputeUs = 1 }] }]
    };

    [Fact]
    public void Partial_empty_pages_keep_coverage_counts_truncation_and_continuations()
    {
        var result = ApiMapping.ToPublic(new App.CodeSearchPage { Status = App.CodeSearchStatus.Partial,
            Coverage = new() { Total = 3, Complete = 1, Unavailable = 2 },
            Repositories = [new() { RepositoryId = 9, Repository = "github.com/owner/repo", State = App.SearchCoverageState.Unavailable, Failure = App.SearchCoverageFailure.Unavailable },
                new() { RepositoryId = 10, Repository = "github.com/owner/new", State = App.SearchCoverageState.Unavailable, Failure = App.SearchCoverageFailure.NotIndexed }],
            Execution = new() { WorkUnits = 4, ArtifactsExamined = 3, RetainedResults = 2, PartialReasons = [App.SearchPartialReason.WorkLimit] },
            Continuation = "opaque", ScopeReduced = true, OutputTruncated = true });
        Assert.Equal(CodeSearchStatus.Partial, result.Status); Assert.Empty(result.Results);
        Assert.Equal("opaque", result.Continuation); Assert.Equal(3, result.Coverage.Total);
        Assert.Equal([SearchCoverageFailure.Unavailable, SearchCoverageFailure.NotIndexed], result.Repositories.Select(x => x.Failure));
        var json = JsonSerializer.Serialize(result, ApiJson.Options);
        Assert.DoesNotContain("artifactsExamined", json); Assert.DoesNotContain("retainedResults", json); Assert.DoesNotContain("buildId", json);
        Assert.Contains("workLimit", json);
        // A consumer accepts additive response fields; server request deserialization remains strict.
        var tolerant = new JsonSerializerOptions(ApiJson.Options) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip };
        Assert.Equal(result.Status, JsonSerializer.Deserialize<CodeSearchPage>(json[..^1] + ",\"futureField\":true}", tolerant)!.Status);
    }
    [Fact]
    public void Catalogue_outputs_preserve_addresses_and_partial_read_details()
    {
        const string repository = "github.com/owner/repo"; var revision = new string('d', 40);
        var source = new App.CodeSourceRevision { Repository = repository, RepositoryId = 9007199254740993L, Revision = revision };
        var range = new App.CodeByteRange { Start = 1, End = 5 };
        var execution = new App.CodeSearchExecution { WorkUnits = 17, ArtifactsExamined = 9, RetainedResults = 4, PartialReasons = [App.SearchPartialReason.Deadline] };
        var tree = ApiMapping.ToPublic(new App.ListCodeTreeResponse { RepositoryId = 1, Repository = repository, Revision = revision, Status = App.CodeReadStatus.Found,
            Entries = [new() { Path = "src/a.cs", Directory = false, SizeBytes = ulong.MaxValue }], Execution = execution, Continuation = "tree" });
        Assert.Equal("18446744073709551615", tree.Entries[0].SizeBytes); Assert.Equal((repository, revision), (tree.Repository, tree.Revision));
        Assert.Equal("tree", tree.Continuation); Assert.Equal("17", tree.Execution!.WorkUnits);
        var symbol = new App.CodeSymbol { Id = 4, Name = "λ", Kind = App.CodeSymbolKind.Function, Bytes = range, ParentId = 1, Lines = new() { Start = 1, End = 3 } };
        var symbols = ApiMapping.ToPublic(new App.ListCodeSymbolsResponse { Repository = repository, Path = "src/a.cs", Revision = revision, Status = App.CodeReadStatus.Found,
            Symbols = [symbol], Execution = execution, Continuation = "symbols" });
        Assert.Equal(CodeSymbolKind.Function, symbols.Symbols[0].Kind); Assert.Equal("5", symbols.Symbols[0].Bytes.End); Assert.Equal((4u, 1u), (symbols.Symbols[0].Id, symbols.Symbols[0].ParentId!.Value));
        Assert.Equal(new CodeLineRange { Start = 1, End = 3 }, symbols.Symbols[0].Lines); Assert.Equal("symbols", symbols.Continuation);
        var chunks = ApiMapping.ToPublic(new App.ReadCodeChunksResponse { Repository = repository, Path = "src/a.cs", Revision = revision, Status = App.CodeReadStatus.Found, Truncated = true,
            Chunks = [new() { Bytes = range, Lines = new() { Start = 1, End = 2 }, Content = "λab", Highlights = [range] }], Execution = execution });
        Assert.Equal("λab", chunks.Chunks[0].Content); Assert.Equal("1", chunks.Chunks[0].Highlights[0].Start); Assert.True(chunks.Truncated);
        Assert.Equal(new CodeLineRange { Start = 1, End = 2 }, chunks.Chunks[0].Lines);
        var lookup = ApiMapping.ToPublic(new App.LookupCodeSymbolsResponse { Status = App.CodeSearchStatus.Partial,
            Matches = [new() { Source = source, Path = "src/a.cs", Status = App.CodeReadStatus.Found, Symbol = symbol }],
            HasMore = true, OutputTruncated = true, Execution = execution });
        Assert.Equal("λ", lookup.Matches[0].Symbol!.Name); Assert.True(lookup.HasMore); Assert.True(lookup.OutputTruncated);
        Assert.Equal((repository, "9007199254740993", "src/a.cs", revision), (lookup.Matches[0].Repository, lookup.Matches[0].RepositoryId, lookup.Matches[0].Path, lookup.Matches[0].Revision));
        var completion = ApiMapping.ToPublic(new App.CompleteCodeResponse { Status = App.CodeSearchStatus.Partial,
            Suggestions = ["λ"], ScopeReduced = true, HasMore = true, Execution = execution });
        Assert.Equal("λ", completion.Suggestions[0]); Assert.True(completion.ScopeReduced); Assert.True(completion.HasMore);
        var json = JsonSerializer.Serialize(new object[] { tree, symbols, chunks, lookup }, ApiJson.Options);
        foreach (var internalField in new[] { "buildId", "attempt", "partition", "fileOrdinal", "symbolOrdinal", "snapshotRevision", "evidence" })
            Assert.DoesNotContain(internalField, json, StringComparison.OrdinalIgnoreCase);
    }

    // Public dependency and security enums mirror the application's by name, so mapping by name covers every value.
    [Fact]
    public void Dependency_and_security_enums_mirror_the_application_by_name()
    {
        (Type Public, Type Application)[] pairs =
        [
            (typeof(DependencyEcosystem), typeof(Dep.DependencyEcosystem)), (typeof(PackageOrigin), typeof(Dep.PackageOrigin)),
            (typeof(DependencyDirectness), typeof(Dep.DependencyDirectness)), (typeof(DependencyKind), typeof(Dep.DependencyKind)),
            (typeof(DependencyReferenceKind), typeof(Dep.DependencyReferenceKind)), (typeof(DependencyFileKind), typeof(Dep.DependencyFileKind)),
            (typeof(DependencySourceKind), typeof(Dep.DependencySourceKind)), (typeof(DependencyCoverageState), typeof(Dep.DependencyCoverageState)),
            (typeof(SecuritySeverity), typeof(Vul.SecuritySeverity)), (typeof(SecurityFindingState), typeof(Vul.SecurityFindingState)),
            (typeof(SecurityFindingOrigin), typeof(Vul.SecurityFindingOrigin)), (typeof(SecurityClassification), typeof(Vul.SecurityClassification)),
            (typeof(SecurityMatchKind), typeof(Vul.SecurityMatchKind)), (typeof(SecurityUncertainReason), typeof(Vul.SecurityUncertainReason)),
            (typeof(SecurityResolution), typeof(Vul.SecurityResolution)), (typeof(SecurityDismissalReason), typeof(Vul.VulnerabilityDismissalReason)),
            (typeof(SecurityFindingSort), typeof(Vul.SecurityFindingSort)), (typeof(RepositorySecurityState), typeof(Vul.RepositorySecurityState)),
            (typeof(AdvisoryRangeKind), typeof(Vul.AdvisoryRangeKind)), (typeof(AdvisoryRangeEventKind), typeof(Vul.AdvisoryRangeEventKind))
        ];
        Assert.All(pairs, x => Assert.Equal(Enum.GetNames(x.Application), Enum.GetNames(x.Public)));
    }

    // Finding IDs are decimal strings, counts numbers, enums camel-case names, and advisory sources name their database and SPDX licence.
    [Fact]
    public void Findings_carry_decimal_ids_enum_names_and_source_attribution()
    {
        var heading = new Vul.SecurityAdvisoryHeading { GroupId = 1, AdvisoryId = "GHSA-6q48-6c7w-9gw2", Title = "certifi", Severity = Vul.SecuritySeverity.NotCalculated,
            Classification = Vul.SecurityClassification.Vulnerability };
        var row = new Vul.SecurityFindingRow
        {
            FindingId = 9007199254740993L, RepositoryId = 7, RepositoryName = "github.com/acme/api", Advisory = heading, Ecosystem = Dep.DependencyEcosystem.GithubActions,
            PackageName = "actions/checkout", Origin = Vul.SecurityFindingOrigin.ActionTag, Subject = "v4", ManifestPath = ".github/workflows/ci.yml", IsDirect = null,
            Severity = Vul.SecuritySeverity.NotCalculated, FixedVersions = [], State = Vul.SecurityFindingState.Uncertain,
            FirstDetectedAt = new(2026, 10, 26, 16, 50, 0, TimeSpan.Zero), Revision = 1
        };
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ApiMapping.ToPublic(new Vul.ListSecurityFindingsResponse { Findings = [row], Total = 1, TotalCapped = false }), ApiJson.Options));
        var finding = json.RootElement.GetProperty("findings")[0];
        Assert.Equal(("9007199254740993", "github.com/acme/api", "githubActions", "actionTag", "uncertain", "notCalculated"),
            (finding.GetProperty("findingId").GetString(), finding.GetProperty("repository").GetString(), finding.GetProperty("ecosystem").GetString(),
                finding.GetProperty("origin").GetString(), finding.GetProperty("state").GetString(), finding.GetProperty("advisory").GetProperty("severity").GetString()));
        foreach (var internalField in new[] { "repositoryId", "groupId", "revision" }) Assert.False(finding.TryGetProperty(internalField, out _));
        var source = ApiMapping.ToPublic(new Vul.AdvisoryAttribution { OsvId = "PYSEC-2026-4320", Database = Vul.AdvisorySourceDatabase.Pysec,
            Licence = Vul.AdvisorySourceLicence.CcBy40, RecordUrl = "https://osv.dev/x" });
        Assert.Equal(("pysec", "CC-BY-4.0"), (source.Database, source.Licence));
    }

}
