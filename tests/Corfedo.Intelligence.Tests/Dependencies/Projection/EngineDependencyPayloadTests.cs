using System.Text.Json.Nodes;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Dependencies.Projection;

namespace Corfedo.Intelligence.Tests.Dependencies.Projection;

[Trait("Category", "Unit")]
public sealed class EngineDependencyPayloadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_valid_payload_decodes_every_row_from_the_accepted_pins()
    {
        using var f = new EngineArtifactFixture();
        var result = await ReadAsync(f, DependencyPayloads.Sample());

        Assert.Equal(["bad/package.json", "go.sum", "package-lock.json", "package.json"], result.Files.Select(x => x.Path));
        Assert.Equal((DependencyFileOutcome.Malformed, "syntax"), (result.Files[0].Outcome, result.Files[0].Code));
        Assert.Equal((DependencyEcosystem.Go, DependencyFileKind.Checksums), (result.Files[1].Ecosystem, result.Files[1].Kind));
        Assert.Equal(["4.17.21", "4.17.20", "1.0.0"], result.Packages.Select(x => x.Version));
        Assert.Equal((DependencySourceKind.Git, "https://github.com/x/a.git", DependencyReferenceKind.Commit, DependencyKind.Dev),
            (result.Packages[2].SourceKind!.Value, result.Packages[2].Source, result.Packages[2].ReferenceKind!.Value, result.Packages[2].Kind!.Value));
        Assert.Null(result.Packages[0].SourceKind);
        Assert.Equal([0, 1, null, null], result.Requirements.Select(x => x.ResolvedTo));
        Assert.Equal([DependencyResolution.LockfilePath, DependencyResolution.LockfilePath, null, null], result.Requirements.Select(x => x.Resolution));
        Assert.Equal((DependencyReferenceKind.Symbolic, "main"), (result.Requirements[3].ReferenceKind!.Value, result.Requirements[3].Reference));
        Assert.Equal([DependencyHashKind.GoModuleH1, DependencyHashKind.GoModH1, DependencyHashKind.NpmIntegrity, DependencyHashKind.NpmIntegrity],
            result.Hashes.Select(x => x.Kind));
        Assert.Equal([DependencyHashAlgorithm.Sha256, DependencyHashAlgorithm.Sha256, DependencyHashAlgorithm.Sha512, DependencyHashAlgorithm.Sha1],
            result.Hashes.Select(x => x.Algorithm!.Value));
        Assert.Equal(("github.com/x/lib", "v1.2.0", (int?)null), (result.Hashes[0].Name, result.Hashes[0].Version, result.Hashes[0].Package));
        Assert.Equal((PublishedPackageSource.ManifestName, 3), (result.Published[0].Source, result.Published[0].File));
    }

    // A local package states the repository directory of its project, the root as empty; the projection output keeps it by package.
    [Fact]
    public async Task A_local_package_decodes_its_directory()
    {
        var payload = DependencyPayloads.Sample();
        Local(payload)["directory"] = "packages/a: b\\c";
        var root = Local(payload, 1);
        root["directory"] = "";
        using var f = new EngineArtifactFixture();
        var result = await ReadAsync(f, payload);

        Assert.Equal(["packages/a: b\\c", "", null], result.Packages.Select(x => x.Directory));
        Assert.Equal(new Dictionary<int, string> { [0] = "packages/a: b\\c", [1] = "" }, DependencyProjectionOutput.From(result).Directories);
    }

    [Fact]
    public async Task A_specification_decodes_strength_version_supplied_constraint_condition_and_gap()
    {
        var payload = DependencyPayloads.Sample();
        payload["requirements"]![2]!["supplied"] = Supplied("package.json", "leftPadVersion", "^1.3.0");
        payload["requirements"]![2]!["condition"] = "'$(TargetFramework)' == 'net472'";
        payload["requirements"]![3]!["reference_kind"] = null;
        payload["requirements"]![3]!["reference"] = null;
        payload["requirements"]![3]!["gap"] = new JsonObject { ["kind"] = "unresolved_property", ["detail"] = "a.version" };
        using var f = new EngineArtifactFixture();
        var result = await ReadAsync(f, payload);

        Assert.Equal([DependencyStrength.Strict, DependencyStrength.Strict, DependencyStrength.Strict, null], result.Requirements.Select(x => x.Strength));
        Assert.Equal([null, "4.17.20", null, null], result.Requirements.Select(x => x.Version));
        Assert.Equal(new EngineSupplied { Value = "^1.3.0", Path = "package.json", Property = "leftPadVersion" }, result.Requirements[2].Supplied);
        Assert.Equal([null, null, "'$(TargetFramework)' == 'net472'", null], result.Requirements.Select(x => x.Condition));
        Assert.Equal(new EngineGap { Kind = DependencyGapKind.UnresolvedProperty, Detail = "a.version" }, result.Requirements[3].Gap);
        Assert.Equal([true, true, false, true], result.Requirements.Select(x => x.Supplied is null));
    }

    [Fact]
    public async Task Every_specification_token_of_the_engine_decodes()
    {
        string[] strengths = ["strict", "minimum", "preferred"];
        string[] gaps = ["empty", "unresolved_property", "catalog_alias", "managed_outside_checkout", "unsupported_form"];
        var payload = DependencyPayloads.Sample();
        var requirements = (JsonArray)payload["requirements"]!;
        foreach (var (token, i) in strengths.Select((x, i) => (x, i)))
            requirements.Add(Row(payload, "requirements", 2, x => { x["strength"] = token; x["name"] = $"s{i}"; }));
        foreach (var (token, i) in gaps.Select((x, i) => (x, i)))
            requirements.Add(Row(payload, "requirements", 2, x =>
            {
                x["reference_kind"] = null; x["strength"] = null; x["gap"] = new JsonObject { ["kind"] = token, ["detail"] = null }; x["name"] = $"g{i}";
            }));

        using var f = new EngineArtifactFixture();
        var rows = (await ReadAsync(f, payload)).Requirements.Skip(4).ToArray();
        Assert.Equal(Enum.GetValues<DependencyStrength>(), rows.Take(3).Select(x => x.Strength!.Value));
        Assert.Equal(Enum.GetValues<DependencyGapKind>(), rows.Skip(3).Select(x => x.Gap!.Kind));
    }

    [Fact]
    public async Task NuGet_constraints_follow_nuget_version_semantics()
    {
        using var f = new EngineArtifactFixture();
        var result = await ReadAsync(f, DependencyPayloads.Engine("nuget"));

        var bare = result.Requirements.First(x => x.Constraint == "4.3.0");
        Assert.Equal<(DependencyReferenceKind?, DependencyStrength?, string?)>((DependencyReferenceKind.Range, DependencyStrength.Minimum, "4.3.0"),
            (bare.ReferenceKind, bare.Strength, bare.Version));
        var interval = result.Requirements.First(x => x.Constraint == "[13.0.3, )");
        Assert.Equal<(DependencyReferenceKind?, DependencyStrength?, string?)>((DependencyReferenceKind.Range, DependencyStrength.Strict, null),
            (interval.ReferenceKind, interval.Strength, interval.Version));
    }

    [Fact]
    public async Task Contexts_decode_with_their_files_and_refinements_and_rows_refer_to_them_by_index()
    {
        using var f = new EngineArtifactFixture();
        var result = await ReadAsync(f, DependencyPayloads.Engine("nuget"));

        var lockfile = result.Files.Select((x, i) => (x, i)).Single(x => x.x.Path == "packages.lock.json").i;
        Assert.Equal([(lockfile, "net8.0", null), (lockfile, "net8.0/linux-x64", 0), (lockfile, "net9.0", (int?)null)],
            result.Contexts.Select(x => (x.File, x.Name, x.Refines)));
        var native = result.Packages.Single(x => x.Name == "runtime.linux-x64.MessagePack.Native");
        Assert.Equal([1], native.Contexts);
        Assert.Equal(1, result.Requirements.Single(x => x.Name == native.Name).Context);
    }

    [Fact]
    public async Task Pulumi_schema_one_requirements_keep_git_subpaths_refs_and_local_locations()
    {
        using var f = new EngineArtifactFixture();
        var result = await ReadAsync(f, DependencyPayloads.Engine("pulumi"));

        Assert.Equal(["Pulumi.yaml", "components/PulumiPlugin.json", "unsupported/Pulumi.yaml"], result.Files.Select(x => x.Path));
        Assert.All(result.Files, x => Assert.Equal((DependencyEcosystem.Pulumi, DependencyFileKind.Manifest), (x.Ecosystem, x.Kind)));
        Assert.Equal((DependencyFileOutcome.UnsupportedFormat, "package-form"), (result.Files[2].Outcome, result.Files[2].Code));
        Assert.Empty(result.Packages); Assert.Empty(result.Hashes); Assert.Empty(result.Published);
        Assert.Equal(["networking", "pinned", "local", "unpinned", "shared", "local"], result.Requirements.Select(x => x.Name));
        Assert.Equal([0, 0, 0, 0, 1, 1], result.Requirements.Select(x => x.File));
        Assert.Equal(["https://github.com/acme/pulumi-networking.git/components/shared", "https://git.example/acme/components.git/networking",
            "../../components/shared", "https://github.com/acme/pulumi-database", "https://git.example/acme/shared.git/python", "./nested"],
            result.Requirements.Select(x => x.Source));
        Assert.Equal([DependencySourceKind.Git, DependencySourceKind.Git, DependencySourceKind.Local, DependencySourceKind.Git,
            DependencySourceKind.Git, DependencySourceKind.Local], result.Requirements.Select(x => x.SourceKind));
        Assert.Equal(["v1.3.0", "0123456789abcdef0123456789abcdef01234567", "", "", "v2.0.0", ""], result.Requirements.Select(x => x.Constraint));
        Assert.Equal([DependencyReferenceKind.Symbolic, DependencyReferenceKind.Commit, DependencyReferenceKind.Location, null,
            DependencyReferenceKind.Symbolic, DependencyReferenceKind.Location], result.Requirements.Select(x => x.ReferenceKind));
        Assert.Equal(["v1.3.0", "0123456789abcdef0123456789abcdef01234567", null, null, "v2.0.0", null], result.Requirements.Select(x => x.Reference));
        Assert.All(result.Requirements, x =>
        {
            Assert.Equal((DependencyEcosystem.Pulumi, DependencyKind.Runtime), (x.Ecosystem, x.Kind!.Value));
            Assert.Null(x.Namespace); Assert.Null(x.From); Assert.Null(x.ResolvedTo); Assert.Null(x.Resolution);
        });
    }

    [Theory]
    [InlineData("unsupported file")] [InlineData("unknown code")] [InlineData("source kind")] [InlineData("commit")] [InlineData("local reference")]
    public async Task Pulumi_evidence_keeps_strict_file_token_and_provenance_validation(string mutation)
    {
        var payload = DependencyPayloads.Engine("pulumi");
        switch (mutation)
        {
            case "unsupported file": payload["requirements"]![0]!["file"] = 2; break;
            case "unknown code": payload["files"]![2]!["code"] = "packages-form"; break;
            case "source kind": payload["requirements"]![0]!["source_kind"] = null; break;
            case "commit": payload["requirements"]![1]!["reference"] = "01234567"; break;
            case "local reference": payload["requirements"]![2]!["reference"] = "../../components/shared"; break;
        }
        using var f = new EngineArtifactFixture();
        await Assert.ThrowsAsync<ArtifactValidationException>(() => ReadAsync(f, payload));
    }

    [Fact]
    public async Task Every_closed_list_token_of_the_engine_decodes()
    {
        string[] hashKinds = ["npm-integrity", "yarn-tarball-sha1", "yarn-cache-checksum", "cargo-crate", "nuget-content", "python-distribution",
            "composer-dist", "pub-archive", "hex-inner", "hex-outer", "gem-file", "stack-cabal-file", "stack-pantry-tree", "go-module-h1", "go-mod-h1",
            "terraform-h1", "terraform-zip"];
        string[] ecosystems = ["npm", "cargo", "pypi", "maven", "nuget", "go", "rubygems", "packagist", "pub", "hex", "hackage", "swift", "vcpkg",
            "conan", "docker", "gradle", "terraform", "github-actions", "pulumi"];
        string[] outcomes = ["parsed", "oversized", "malformed", "not_utf8", "unsupported_format", "excluded", "budget_exceeded"];
        var payload = DependencyPayloads.Sample();
        var hashes = (JsonArray)payload["hashes"]!;
        foreach (var kind in hashKinds)
            hashes.Add(Row(payload, "hashes", 2, x => { x["kind"] = kind; x["algorithm"] = null; }));
        var files = (JsonArray)payload["files"]!;
        foreach (var ecosystem in ecosystems)
            files.Add(new JsonObject { ["path"] = $"x/{ecosystem}", ["ecosystem"] = ecosystem, ["kind"] = "lockfile", ["format"] = "f", ["bytes"] = 1,
                ["outcome"] = "excluded", ["code"] = null });
        foreach (var outcome in outcomes)
            files.Add(new JsonObject { ["path"] = $"y/{outcome}", ["ecosystem"] = "npm", ["kind"] = "manifest", ["format"] = "f", ["bytes"] = 1,
                ["outcome"] = outcome, ["code"] = outcome == "malformed" ? "invalid-value" : outcome == "unsupported_format" ? "hash-scheme" : null });
        foreach (var (token, i) in new[] { "runtime", "dev", "build", "peer", "optional" }.Select((x, i) => (x, i)))
            ((JsonArray)payload["requirements"]!).Add(Row(payload, "requirements", 2, x => { x["dep_kind"] = token; x["name"] = $"k{i}"; }));
        foreach (var token in new[] { "explicit_id", "assembly_name", "filename_stem", "setup_literal", "setup_conditional" })
            ((JsonArray)payload["published"]!).Add(Row(payload, "published", 0, x => x["source"] = token));

        using var f = new EngineArtifactFixture();
        var result = await ReadAsync(f, payload);
        Assert.Equal(Enum.GetValues<DependencyHashKind>(), result.Hashes.Skip(4).Select(x => x.Kind));
        Assert.Equal(Enum.GetValues<DependencyEcosystem>(), result.Files.Skip(4).Take(ecosystems.Length).Select(x => x.Ecosystem));
        Assert.Equal(Enum.GetValues<DependencyFileOutcome>(), result.Files.Skip(4 + ecosystems.Length).Select(x => x.Outcome));
        Assert.Equal(Enum.GetValues<DependencyKind>(), result.Requirements.Skip(4).Select(x => x.Kind!.Value));
        Assert.Equal(Enum.GetValues<PublishedPackageSource>().Order(), result.Published.Select(x => x.Source).Order());
    }

    [Fact]
    public async Task A_versions_file_decodes_as_an_outcome_without_evidence()
    {
        var payload = DependencyPayloads.Sample();
        ((JsonArray)payload["files"]!).Add(new JsonObject { ["path"] = "gradle/libs.versions.toml", ["ecosystem"] = "gradle", ["kind"] = "versions",
            ["format"] = "gradle-version-catalog", ["bytes"] = 1, ["outcome"] = "parsed", ["code"] = null });
        using var f = new EngineArtifactFixture();
        var result = await ReadAsync(f, payload);
        Assert.Equal((DependencyEcosystem.Gradle, DependencyFileKind.Versions, DependencyFileOutcome.Parsed),
            (result.Files[^1].Ecosystem, result.Files[^1].Kind, result.Files[^1].Outcome));
    }

    public static TheoryData<string> Invalid => [.. Mutations.Keys];

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task A_payload_breaking_an_invariant_is_invalid(string mutation)
    {
        var payload = DependencyPayloads.Sample();
        Mutations[mutation](payload);
        using var f = new EngineArtifactFixture();
        await Assert.ThrowsAsync<ArtifactValidationException>(() => ReadAsync(f, payload));
    }

    [Fact]
    public async Task Another_schema_version_is_unsupported_even_with_other_fields()
    {
        using var f = new EngineArtifactFixture();
        await Assert.ThrowsAsync<UnsupportedDependencySchemaException>(() => ReadAsync(f, new JsonObject { ["schema_version"] = 2, ["files"] = new JsonArray(),
            ["evidence"] = new JsonObject() }, status: "Empty"));
        using var g = new EngineArtifactFixture();
        await Assert.ThrowsAsync<ArtifactValidationException>(() => ReadAsync(g, new JsonObject { ["schema_version"] = "1" }, status: "Empty"));
    }

    [Fact]
    public async Task The_dataset_status_must_agree_with_the_payload_and_a_disabled_dataset_has_no_evidence()
    {
        using (var f = new EngineArtifactFixture())
            await Assert.ThrowsAsync<ArtifactValidationException>(() => ReadAsync(f, DependencyPayloads.Sample(), status: "Empty"));
        using (var f = new EngineArtifactFixture())
            await Assert.ThrowsAsync<ArtifactValidationException>(() => ReadAsync(f, DependencyPayloads.Empty(), status: "Complete"));
        using (var f = new EngineArtifactFixture())
            Assert.Empty((await ReadAsync(f, DependencyPayloads.Empty())).Files);

        using var d = new EngineArtifactFixture();
        var manifest = d.Manifest([.. d.Shards()]);
        var pinned = await d.ValidateAsync(manifest, cancellationToken: Ct);
        var result = await DependencyArtifacts.ReadAsync(Reader(d), pinned.ManifestReference, null, Ct);
        Assert.Empty(result.Files); Assert.Empty(result.Packages);
    }

    [Fact]
    public async Task A_changed_or_missing_accepted_artifact_is_a_storage_fault()
    {
        using var f = new EngineArtifactFixture();
        var (manifest, dependencies) = await PinAsync(f, DependencyPayloads.Sample(), "Complete");
        await File.WriteAllTextAsync(f.Source(dependencies), "changed accepted artifact", Ct);
        await Assert.ThrowsAsync<ArtifactIntegrityException>(() => DependencyArtifacts.ReadAsync(Reader(f), manifest, dependencies, Ct));
        File.Delete(f.Source(dependencies));
        await Assert.ThrowsAnyAsync<IOException>(() => DependencyArtifacts.ReadAsync(Reader(f), manifest, dependencies, Ct));
    }

    // Makes a package of the sample a local workspace package.
    private static JsonNode Local(JsonObject payload, int index = 0)
    {
        var package = payload["packages"]![index]!;
        (package["source_kind"], package["source"], package["reference_kind"], package["reference"]) = ("local", "packages/a", "location", null);
        return package;
    }

    private static readonly Dictionary<string, Action<JsonObject>> Mutations = new()
    {
        ["unknown root field"] = x => x["extra"] = 1,
        ["missing row field"] = x => ((JsonObject)x["packages"]![0]!).Remove("reference"),
        ["unknown row field"] = x => x["files"]![0]!["exact"] = true,
        ["file index out of range"] = x => x["packages"]![0]!["file"] = 9,
        ["negative index"] = x => x["packages"]![0]!["file"] = -1,
        ["package in an unparsed file"] = x => x["packages"]![0]!["file"] = 0,
        ["package in a checksums file"] = x => x["packages"]![0]!["file"] = 1,
        ["evidence in a versions file"] = x => x["files"]![2]!["kind"] = "versions",
        ["published in a checksums file"] = x => x["published"]![0]!["file"] = 1,
        ["requirement from another file's package"] = x => x["requirements"]![3]!["from"] = 0,
        ["resolution in another file"] = x => { x["requirements"]![3]!["resolved_to"] = 0; x["requirements"]![3]!["resolution"] = "lockfile_path"; },
        ["resolution without a package"] = x => x["requirements"]![2]!["resolution"] = "lockfile_entry",
        ["package without a resolution"] = x => x["requirements"]![0]!["resolution"] = null,
        ["hash with two owners"] = x => x["hashes"]![2]!["requirement"] = 0,
        ["hash without an owner"] = x => x["hashes"]![2]!["package"] = null,
        ["name hash outside a checksums file"] = x => { x["hashes"]![2]!["package"] = null; x["hashes"]![2]!["name"] = "lodash"; x["hashes"]![2]!["version"] = "1"; },
        ["package hash in a checksums file"] = x => { x["hashes"]![0]!["name"] = null; x["hashes"]![0]!["version"] = null; x["hashes"]![0]!["package"] = 0; },
        ["hash name without version"] = x => x["hashes"]![0]!["version"] = null,
        ["hash owner in another file"] = x => x["hashes"]![2]!["file"] = 3,
        ["empty hash value"] = x => x["hashes"]![2]!["value"] = "",
        ["hash value over its bound"] = x => x["hashes"]![2]!["value"] = new string('a', 257),
        ["source without its kind"] = x => x["packages"]![0]!["source"] = "https://registry.npmjs.org",
        ["reference without its kind"] = x => x["packages"]![0]!["reference"] = "main",
        ["reference of a version"] = x => { x["packages"]![0]!["reference"] = "4.17.21"; },
        ["location with a registry source"] = x => { x["packages"]![0]!["reference_kind"] = "location"; x["packages"]![0]!["source_kind"] = "registry"; },
        ["directory of a registry package"] = x => x["packages"]![0]!["directory"] = "packages/a",
        ["directory that leaves its parent"] = x => Local(x)["directory"] = "packages/../..",
        ["directory with a dot segment"] = x => Local(x)["directory"] = "./packages/a",
        ["directory with an empty segment"] = x => Local(x)["directory"] = "packages/a/",
        ["directory with a control character"] = x => Local(x)["directory"] = "packages/a\r",
        ["missing directory"] = x => ((JsonObject)x["packages"]![0]!).Remove("directory"),
        ["abbreviated commit"] = x => x["packages"]![2]!["reference"] = "4c129667",
        ["commit that is not hexadecimal"] = x => x["packages"]![2]!["reference"] = new string('g', 40),
        ["digest without an algorithm"] = x => { x["packages"]![2]!["reference_kind"] = "digest"; x["packages"]![2]!["reference"] = ":abc"; },
        ["digest without hexadecimal"] = x => { x["packages"]![2]!["reference_kind"] = "digest"; x["packages"]![2]!["reference"] = "sha256:xyz"; },
        ["source over its bound"] = x => x["packages"]![2]!["source"] = "https://x/" + new string('a', 2048),
        ["empty name"] = x => x["packages"]![0]!["name"] = "",
        ["empty optional value"] = x => x["packages"]![0]!["namespace"] = "",
        ["control character"] = x => x["requirements"]![0]!["constraint"] = "^4\n",
        ["multi-byte value over its byte bound"] = x => x["packages"]![0]!["version"] = new string('é', 129),
        ["unknown ecosystem"] = x => x["packages"]![0]!["ecosystem"] = "bun",
        ["unknown hash kind"] = x => x["hashes"]![2]!["kind"] = "sha512",
        ["unknown outcome"] = x => x["files"]![0]!["outcome"] = "skipped",
        ["unknown code"] = x => x["files"]![0]!["code"] = "json-syntax",
        ["malformed without a code"] = x => x["files"]![0]!["code"] = null,
        ["parsed with a code"] = x => x["files"]![1]!["code"] = "syntax",
        ["unsupported with a malformed code"] = x => { x["files"]![0]!["outcome"] = "unsupported_format"; },
        ["required token null"] = x => x["files"]![0]!["kind"] = null,
        ["number as string"] = x => x["files"]![0]!["bytes"] = "12",
        ["boolean as number"] = x => x["packages"]![0]!["is_direct"] = 1,
        ["array instead of rows"] = x => x["packages"] = new JsonObject(),
        ["contexts out of order"] = x => WithContexts(x)["packages"]![0]!["contexts"] = new JsonArray(1, 0),
        ["repeated context"] = x => WithContexts(x)["packages"]![0]!["contexts"] = new JsonArray(0, 0),
        ["context as a name"] = x => WithContexts(x)["requirements"]![0]!["context"] = "net8.0",
        ["context index out of range"] = x => WithContexts(x)["requirements"]![0]!["context"] = 3,
        ["empty context name"] = x => WithContexts(x)["contexts"]![0]!["name"] = "",
        ["context name over its bound"] = x => WithContexts(x)["contexts"]![0]!["name"] = new string('a', 257),
        ["context name repeated in a file"] = x => WithContexts(x)["contexts"]![1]!["name"] = "net8.0",
        ["context in an unparsed file"] = x => WithContexts(x)["contexts"]![0]!["file"] = 0,
        ["contexts out of file order"] = x => WithContexts(x)["contexts"]![0]!["file"] = 3,
        ["package context of another file"] = x => { WithContexts(x)["contexts"]![2]!["file"] = 3; x["contexts"]![2]!["refines"] = null; x["packages"]![0]!["contexts"] = new JsonArray(2); },
        ["context refining itself"] = x => WithContexts(x)["contexts"]![2]!["refines"] = 2,
        ["context refining a refining context"] = x => WithContexts(x)["contexts"]![0]!["refines"] = 2,
        ["link outside its target's contexts"] = x => { WithContexts(x)["packages"]![0]!["contexts"] = new JsonArray(0); x["requirements"]![0]!["context"] = 1; },
        ["link outside its requiring package's contexts"] = x => { WithContexts(x)["packages"]![2]!["contexts"] = new JsonArray(0); x["requirements"]![1]!["context"] = 1; },
        ["supplied constraint without a file"] = x => x["requirements"]![2]!["supplied"] = Supplied("", null, "1.0.0"),
        ["empty supplied constraint"] = x => x["requirements"]![2]!["supplied"] = Supplied("package.json", null, ""),
        ["empty supplied property"] = x => x["requirements"]![2]!["supplied"] = Supplied("package.json", "", "1.0.0"),
        ["unknown supplied constraint field"] = x =>
        {
            var supplied = Supplied("package.json", null, "1.0.0");
            supplied["line"] = 3;
            x["requirements"]![2]!["supplied"] = supplied;
        },
        ["missing specification field"] = x => ((JsonObject)x["requirements"]![0]!).Remove("gap"),
        ["gap with a reference kind"] = x => x["requirements"]![0]!["gap"] = new JsonObject { ["kind"] = "empty", ["detail"] = null },
        ["no reference kind and no gap"] = x => { x["requirements"]![3]!["reference_kind"] = null; x["requirements"]![3]!["reference"] = null; },
        ["unknown gap kind"] = x =>
        {
            x["requirements"]![3]!["reference_kind"] = null; x["requirements"]![3]!["reference"] = null;
            x["requirements"]![3]!["gap"] = new JsonObject { ["kind"] = "missing", ["detail"] = null };
        },
        ["strength of a symbolic reference"] = x => x["requirements"]![3]!["strength"] = "strict",
        ["range without a strength"] = x => x["requirements"]![0]!["strength"] = null,
        ["unknown strength"] = x => x["requirements"]![0]!["strength"] = "soft",
        ["version kind without a version"] = x => x["requirements"]![1]!["version"] = null,
        ["version of a strict range"] = x => x["requirements"]![0]!["version"] = "4.17.21",
        ["version of a symbolic reference"] = x => x["requirements"]![3]!["version"] = "main",
        ["empty condition"] = x => x["requirements"]![0]!["condition"] = "",
        ["condition over its bound"] = x => x["requirements"]![0]!["condition"] = new string('a', 1025),
        ["condition as an object"] = x => x["requirements"]![0]!["condition"] = new JsonObject { ["kind"] = "maven_profile", ["expression"] = "ci" },
        ["unknown file kind"] = x => x["files"]![3]!["kind"] = "versions",
    };

    // The lockfile of the sample (file 2) names net8.0, net9.0 and net9.0/win-x64, which refines net9.0.
    private static JsonObject WithContexts(JsonObject payload)
    {
        payload["contexts"] = new JsonArray(
            new JsonObject { ["file"] = 2, ["name"] = "net8.0", ["refines"] = null },
            new JsonObject { ["file"] = 2, ["name"] = "net9.0", ["refines"] = null },
            new JsonObject { ["file"] = 2, ["name"] = "net9.0/win-x64", ["refines"] = 1 });
        return payload;
    }


    private static JsonObject Supplied(string path, string? property, string value) =>
        new() { ["value"] = value, ["path"] = path, ["property"] = property };

    private static EngineArtifactReader Reader(EngineArtifactFixture f) => new(f.Driver, f.Options);

    private static JsonObject Row(JsonObject payload, string array, int index, Action<JsonObject> change)
    {
        var row = (JsonObject)payload[array]![index]!.DeepClone();
        change(row);
        return row;
    }

    private static async Task<EngineDependencies> ReadAsync(EngineArtifactFixture f, JsonObject payload, string? status = null)
    {
        var (manifest, dependencies) = await PinAsync(f, payload, status ?? (((JsonArray)payload["files"]!).Count == 0 ? "Empty" : "Complete"));
        return await DependencyArtifacts.ReadAsync(Reader(f), manifest, dependencies, Ct);
    }

    private static async Task<(ArtifactReference Manifest, ArtifactReference Dependencies)> PinAsync(EngineArtifactFixture f, JsonObject payload, string status)
    {
        var dependencies = f.Write(ArtifactKind.Dependencies, payload: payload);
        var manifest = f.Manifest([.. f.Shards(), dependencies], datasets: true, mutate: x => x["dependencies"] = status);
        var pinned = await f.ValidateAsync(manifest, datasets: true, cancellationToken: Ct);
        return (pinned.ManifestReference, pinned.Artifacts.Single(x => x.Kind == ArtifactKind.Dependencies));
    }
}
