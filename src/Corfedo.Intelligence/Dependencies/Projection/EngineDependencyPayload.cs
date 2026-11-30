using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Features.Indexing.Artifacts;

namespace Corfedo.Intelligence.Dependencies.Projection;

/// <summary>The payload states a schema version this decoder does not read; a compatible decoder can project it later.</summary>
public sealed class UnsupportedDependencySchemaException() : Exception("The dependency payload has an unsupported schema version.");

public sealed record EngineDependencyFile
{
    public required string Path { get; init; }
    public DependencyEcosystem Ecosystem { get; init; }
    public DependencyFileKind Kind { get; init; }
    public required string Format { get; init; }
    public long Bytes { get; init; }
    public DependencyFileOutcome Outcome { get; init; }
    public string? Code { get; init; }
}

public sealed record EngineDependencyPackage
{
    public int File { get; init; }
    public DependencyEcosystem Ecosystem { get; init; }
    public string? Namespace { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string? Location { get; init; }
    /// <summary>
    /// The repository directory of a local package's project, normalized and relative to the repository root (empty for the
    /// root); null for other packages and when the format states none.
    /// </summary>
    public string? Directory { get; init; }
    public DependencyKind? Kind { get; init; }
    public bool? IsDirect { get; init; }
    public DependencySourceKind? SourceKind { get; init; }
    public string? Source { get; init; }
    public DependencyReferenceKind? ReferenceKind { get; init; }
    public string? Reference { get; init; }
    /// <summary>The file's contexts that contain the package, by index in ascending order; empty when the format names none.</summary>
    public IReadOnlyList<int> Contexts { get; init; } = [];
}

public sealed record EngineDependencyRequirement
{
    public int File { get; init; }
    public int? From { get; init; }
    public DependencyEcosystem Ecosystem { get; init; }
    public string? Namespace { get; init; }
    public required string Name { get; init; }
    public required string Constraint { get; init; }
    public DependencyKind? Kind { get; init; }
    public int? ResolvedTo { get; init; }
    public DependencyResolution? Resolution { get; init; }
    public DependencySourceKind? SourceKind { get; init; }
    public string? Source { get; init; }
    public DependencyReferenceKind? ReferenceKind { get; init; }
    public string? Reference { get; init; }
    /// <summary>The context the requirement is stated in, by index; null when the format names none.</summary>
    public int? Context { get; init; }
    public DependencyStrength? Strength { get; init; }
    public string? Version { get; init; }
    public EngineSupplied? Supplied { get; init; }
    /// <summary>The condition as written when the file makes the declaration conditional; never evaluated.</summary>
    public string? Condition { get; init; }
    public EngineGap? Gap { get; init; }
}

/// <summary>A named part of one file; a context that refines another resolves over that context's graph and adds its own edges.</summary>
public sealed record EngineDependencyContext
{
    public int File { get; init; }
    public required string Name { get; init; }
    /// <summary>The context of the same file this one refines, by index; that context refines none.</summary>
    public int? Refines { get; init; }
}

/// <summary>
/// The constraint another declaration in the checkout supplies to a requirement whose own is empty or a property reference;
/// the requirement's reference kind then classifies <see cref="Value"/>.
/// </summary>
public sealed record EngineSupplied
{
    public required string Value { get; init; }
    public required string Path { get; init; }
    public string? Property { get; init; }
}

/// <summary>Why a requirement's constraint is not classified.</summary>
public sealed record EngineGap
{
    public DependencyGapKind Kind { get; init; }
    public string? Detail { get; init; }
}

public sealed record EngineDependencyHash
{
    public int File { get; init; }
    public int? Package { get; init; }
    public int? Requirement { get; init; }
    public string? Name { get; init; }
    public string? Version { get; init; }
    public DependencyHashKind Kind { get; init; }
    public DependencyHashAlgorithm? Algorithm { get; init; }
    public required string Value { get; init; }
}

public sealed record EnginePublishedPackage
{
    public int File { get; init; }
    public DependencyEcosystem Ecosystem { get; init; }
    public string? Namespace { get; init; }
    public required string Name { get; init; }
    public PublishedPackageSource Source { get; init; }
}

/// <summary>The validated dependency evidence of one build. Indexes refer to positions in these lists.</summary>
public sealed record EngineDependencies
{
    public IReadOnlyList<EngineDependencyFile> Files { get; init; } = [];
    public IReadOnlyList<EngineDependencyPackage> Packages { get; init; } = [];
    public IReadOnlyList<EngineDependencyRequirement> Requirements { get; init; } = [];
    public IReadOnlyList<EngineDependencyHash> Hashes { get; init; } = [];
    public IReadOnlyList<EnginePublishedPackage> Published { get; init; } = [];
    public IReadOnlyList<EngineDependencyContext> Contexts { get; init; } = [];
}

/// <summary>
/// Decodes the schema version 1 <c>Dependencies</c> payload documented in the engine's <c>docs/artifacts.md</c>. Every object
/// has exactly its documented fields, every closed list value is known, and every payload invariant holds; anything else
/// is an <see cref="ArtifactValidationException"/>.
/// </summary>
internal static class EngineDependencyPayload
{
    public const int SchemaVersion = 1;

    private static readonly FrozenDictionary<string, DependencyEcosystem> Ecosystems = Tokens<DependencyEcosystem>('-');
    private static readonly FrozenDictionary<string, DependencyFileKind> FileKinds = Tokens<DependencyFileKind>('_');
    private static readonly FrozenDictionary<string, DependencyFileOutcome> Outcomes = Tokens<DependencyFileOutcome>('_');
    private static readonly FrozenDictionary<string, DependencyKind> Kinds = Tokens<DependencyKind>('_');
    private static readonly FrozenDictionary<string, DependencyResolution> Resolutions = Tokens<DependencyResolution>('_');
    private static readonly FrozenDictionary<string, DependencySourceKind> SourceKinds = Tokens<DependencySourceKind>('_');
    private static readonly FrozenDictionary<string, DependencyReferenceKind> ReferenceKinds = Tokens<DependencyReferenceKind>('_');
    private static readonly FrozenDictionary<string, DependencyHashKind> HashKinds = Tokens<DependencyHashKind>('-');
    private static readonly FrozenDictionary<string, DependencyHashAlgorithm> Algorithms = Tokens<DependencyHashAlgorithm>('_');
    private static readonly FrozenDictionary<string, PublishedPackageSource> PublishedSources = Tokens<PublishedPackageSource>('_');
    private static readonly FrozenDictionary<string, DependencyStrength> Strengths = Tokens<DependencyStrength>('_');
    private static readonly FrozenDictionary<string, DependencyGapKind> GapKinds = Tokens<DependencyGapKind>('_');
    private static readonly FrozenSet<string> MalformedCodes = FrozenSet.Create(StringComparer.Ordinal,
        "syntax", "structure", "xml-depth", "xml-dtd", "limit", "invalid-value");
    private static readonly FrozenSet<string> UnsupportedCodes = FrozenSet.Create(StringComparer.Ordinal, "lockfile-version", "hash-scheme", "uses-form", "package-form");

    private static readonly Shape Root = new("schema_version", "files", "packages", "requirements", "hashes", "published", "contexts");
    private static readonly Shape FileShape = new("path", "ecosystem", "kind", "format", "bytes", "outcome", "code");
    private static readonly Shape PackageShape = new("file", "ecosystem", "namespace", "name", "version", "location", "directory", "dep_kind",
        "is_direct", "source_kind", "source", "reference_kind", "reference", "contexts");
    private static readonly Shape RequirementShape = new("file", "from", "ecosystem", "namespace", "name", "constraint", "dep_kind",
        "resolved_to", "resolution", "source_kind", "source", "reference_kind", "reference", "context", "strength", "version", "supplied", "condition",
        "gap");
    private static readonly Shape SuppliedShape = new("value", "path", "property");
    private static readonly Shape GapShape = new("kind", "detail");
    private static readonly Shape HashShape = new("file", "package", "requirement", "name", "version", "kind", "algorithm", "value");
    private static readonly Shape PublishedShape = new("file", "ecosystem", "namespace", "name", "source");
    private static readonly Shape ContextShape = new("file", "name", "refines");

    /// <summary>Throws <see cref="UnsupportedDependencySchemaException"/> for another schema version.</summary>
    public static EngineDependencies Decode(JsonElement root)
    {
        try
        {
            // The version decides how the rest is read, so it is checked before the field set.
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema_version", out var version)
                || version.ValueKind != JsonValueKind.Number) throw new ArtifactValidationException();
            if (!version.TryGetUInt32(out var schema) || schema != SchemaVersion) throw new UnsupportedDependencySchemaException();
            var fields = Root.Read(root);
            var files = Rows(fields[1], FileShape, File);
            var packages = Rows(fields[2], PackageShape, Package);
            var requirements = Rows(fields[3], RequirementShape, Requirement);
            var hashes = Rows(fields[4], HashShape, Hash);
            var published = Rows(fields[5], PublishedShape, Published);
            var contexts = Rows(fields[6], ContextShape, Context);
            Validate(files, packages, requirements, hashes, published, contexts);
            return new() { Files = files, Packages = packages, Requirements = requirements, Hashes = hashes, Published = published, Contexts = contexts };
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or KeyNotFoundException or OverflowException
            or ArgumentException)
        {
            throw new ArtifactValidationException();
        }
    }

    // Evidence only in parsed files and never in versions files; checksums files hold only name and version hashes; every reference
    // stays in its row's file; contexts follow their files, with names unique per file and one level of refinement; a requirement's
    // context is one of the contexts of the packages it links that list any.
    private static void Validate(EngineDependencyFile[] files, EngineDependencyPackage[] packages, EngineDependencyRequirement[] requirements,
        EngineDependencyHash[] hashes, EnginePublishedPackage[] published, EngineDependencyContext[] contexts)
    {
        bool Parsed(int file, bool checksums) => file < files.Length && files[file] is { Outcome: DependencyFileOutcome.Parsed } f
            && f.Kind != DependencyFileKind.Versions && (f.Kind == DependencyFileKind.Checksums) == checksums;
        bool PackageIn(int? package, int file) => package is not { } i || i < packages.Length && packages[i].File == file;
        bool ContextIn(int? context, int file) => context is not { } i || i < contexts.Length && contexts[i].File == file;
        bool InContext(int? package, int? context) => package is not { } i || context is not { } c || packages[i].Contexts.Count == 0
            || packages[i].Contexts.Contains(c);
        var names = new HashSet<(int, string)>();
        for (var i = 0; i < contexts.Length; i++)
        {
            var c = contexts[i];
            Require(Parsed(c.File, false) && (i == 0 || contexts[i - 1].File <= c.File) && names.Add((c.File, c.Name))
                && (c.Refines is not { } r || r != i && ContextIn(r, c.File) && contexts[r].Refines is null));
        }
        foreach (var p in packages) Require(Parsed(p.File, false) && p.Contexts.All(c => ContextIn(c, p.File)));
        foreach (var p in published) Require(Parsed(p.File, false));
        foreach (var r in requirements)
            Require(Parsed(r.File, false) && PackageIn(r.From, r.File) && PackageIn(r.ResolvedTo, r.File) && r.ResolvedTo.HasValue == r.Resolution.HasValue
                && ContextIn(r.Context, r.File) && InContext(r.From, r.Context) && InContext(r.ResolvedTo, r.Context));
        foreach (var h in hashes)
            Require(Parsed(h.File, h.Name is not null) && PackageIn(h.Package, h.File)
                && (h.Requirement is not { } i || i < requirements.Length && requirements[i].File == h.File));
    }

    private static EngineDependencyFile File(JsonElement[] x)
    {
        var outcome = Token(x[5], Outcomes);
        var code = Optional(x[6], 64);
        Require(outcome switch
        {
            DependencyFileOutcome.Malformed => code is not null && MalformedCodes.Contains(code),
            DependencyFileOutcome.UnsupportedFormat => code is not null && UnsupportedCodes.Contains(code),
            _ => code is null
        });
        var bytes = x[4].GetUInt64();
        Require(bytes <= long.MaxValue);
        return new() { Path = Required(x[0], 4096), Ecosystem = Token(x[1], Ecosystems), Kind = Token(x[2], FileKinds),
            Format = Required(x[3], 64), Bytes = (long)bytes, Outcome = outcome, Code = code };
    }

    private static EngineDependencyPackage Package(JsonElement[] x)
    {
        var row = new EngineDependencyPackage
        {
            File = Index(x[0]), Ecosystem = Token(x[1], Ecosystems), Namespace = Optional(x[2], 512), Name = Required(x[3], 512),
            Version = Text(x[4], 256), Location = Optional(x[5], 4096), Directory = x[6].ValueKind == JsonValueKind.Null ? null : Text(x[6], 4096),
            Kind = OptionalToken(x[7], Kinds), IsDirect = OptionalBoolean(x[8]), SourceKind = OptionalToken(x[9], SourceKinds), Source = Optional(x[10], 2048),
            ReferenceKind = OptionalToken(x[11], ReferenceKinds), Reference = Optional(x[12], 1024), Contexts = Indexes(x[13])
        };
        Provenance(row.SourceKind, row.Source, row.ReferenceKind, row.Reference);
        // Only a local package states a directory: empty for the root, otherwise a repository path.
        Require(row.Directory is null || row.SourceKind == DependencySourceKind.Local && CodeReadPath.Valid(row.Directory, allowRoot: true));
        return row;
    }

    private static EngineDependencyRequirement Requirement(JsonElement[] x)
    {
        var row = new EngineDependencyRequirement
        {
            File = Index(x[0]), From = OptionalIndex(x[1]), Ecosystem = Token(x[2], Ecosystems), Namespace = Optional(x[3], 512),
            Name = Required(x[4], 512), Constraint = Text(x[5], 1024), Kind = OptionalToken(x[6], Kinds), ResolvedTo = OptionalIndex(x[7]),
            Resolution = OptionalToken(x[8], Resolutions), SourceKind = OptionalToken(x[9], SourceKinds), Source = Optional(x[10], 2048),
            ReferenceKind = OptionalToken(x[11], ReferenceKinds), Reference = Optional(x[12], 1024), Context = OptionalIndex(x[13]),
            Strength = OptionalToken(x[14], Strengths), Version = Optional(x[15], 256),
            Supplied = Nested(x[16], SuppliedShape, y => new EngineSupplied
            {
                Value = Required(y[0], 1024), Path = Required(y[1], 4096), Property = Optional(y[2], 512)
            }),
            Condition = Optional(x[17], 1024),
            Gap = Nested(x[18], GapShape, y => new EngineGap { Kind = Token(y[0], GapKinds), Detail = Optional(y[1], 1024) })
        };
        Provenance(row.SourceKind, row.Source, row.ReferenceKind, row.Reference);
        Specification(row);
        return row;
    }

    private static T? Nested<T>(JsonElement value, Shape shape, Func<JsonElement[], T> read) where T : class =>
        value.ValueKind == JsonValueKind.Null ? null : read(shape.Read(value));

    // A gap exactly when the reference kind is not set; a strength exactly for version and range kinds; a version for every
    // version kind and otherwise only for a minimum range.
    private static void Specification(EngineDependencyRequirement r) =>
        Require((r.Gap is null) == (r.ReferenceKind is not null)
            && (r.Strength is not null) == (r.ReferenceKind is DependencyReferenceKind.Version or DependencyReferenceKind.Range)
            && (r.ReferenceKind != DependencyReferenceKind.Version || r.Version is not null)
            && (r.Version is null || r.ReferenceKind == DependencyReferenceKind.Version
                || r.ReferenceKind == DependencyReferenceKind.Range && r.Strength == DependencyStrength.Minimum));

    private static EngineDependencyHash Hash(JsonElement[] x)
    {
        var row = new EngineDependencyHash
        {
            File = Index(x[0]), Package = OptionalIndex(x[1]), Requirement = OptionalIndex(x[2]), Name = Optional(x[3], 512),
            Version = Optional(x[4], 256), Kind = Token(x[5], HashKinds), Algorithm = OptionalToken(x[6], Algorithms), Value = Required(x[7], 256)
        };
        Require((row.Package.HasValue ? 1 : 0) + (row.Requirement.HasValue ? 1 : 0) + (row.Name is null ? 0 : 1) == 1
            && (row.Name is null) == (row.Version is null));
        return row;
    }

    private static EngineDependencyContext Context(JsonElement[] x) => new()
    {
        File = Index(x[0]), Name = Required(x[1], 256), Refines = OptionalIndex(x[2])
    };

    private static EnginePublishedPackage Published(JsonElement[] x) => new()
    {
        File = Index(x[0]), Ecosystem = Token(x[1], Ecosystems), Namespace = Optional(x[2], 512), Name = Required(x[3], 512),
        Source = Token(x[4], PublishedSources)
    };

    // A source needs its kind; a reference is symbolic, a full commit id or a digest; a location identifies only URL and
    // local sources.
    private static void Provenance(DependencySourceKind? sourceKind, string? source, DependencyReferenceKind? referenceKind, string? reference) =>
        Require((source is null || sourceKind is not null)
            && (referenceKind != DependencyReferenceKind.Location || sourceKind is DependencySourceKind.Url or DependencySourceKind.Local)
            && (reference is null || referenceKind switch
            {
                DependencyReferenceKind.Symbolic => true,
                DependencyReferenceKind.Commit => reference.Length is 40 or 64 && reference.All(char.IsAsciiHexDigit),
                DependencyReferenceKind.Digest => Digest(reference),
                _ => false
            }));

    // <algorithm>:<hex>, the algorithm in the OCI digest alphabet.
    private static bool Digest(string value)
    {
        var colon = value.IndexOf(':');
        return colon > 0 && colon < value.Length - 1
            && value.AsSpan(0, colon).IndexOfAnyExcept(DigestAlgorithmCharacters) < 0
            && value.AsSpan(colon + 1).IndexOfAnyExcept(HexCharacters) < 0;
    }
    private static readonly System.Buffers.SearchValues<char> DigestAlgorithmCharacters =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+._-");
    private static readonly System.Buffers.SearchValues<char> HexCharacters = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    private static T[] Rows<T>(JsonElement array, Shape shape, Func<JsonElement[], T> row)
    {
        var result = new T[array.GetArrayLength()];
        var i = 0;
        foreach (var item in array.EnumerateArray()) result[i++] = row(shape.Read(item));
        return result;
    }

    // Indexes, each once, in ascending order.
    private static int[] Indexes(JsonElement value)
    {
        Require(value.ValueKind == JsonValueKind.Array);
        var indexes = value.EnumerateArray().Select(Index).ToArray();
        for (var i = 1; i < indexes.Length; i++) Require(indexes[i - 1] < indexes[i]);
        return indexes;
    }

    private static int Index(JsonElement value)
    {
        var index = value.GetUInt32();
        Require(index <= int.MaxValue);
        return (int)index;
    }
    private static int? OptionalIndex(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : Index(value);
    private static bool? OptionalBoolean(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetBoolean();
    private static T Token<T>(JsonElement value, FrozenDictionary<string, T> tokens) => tokens[value.GetString()!];
    private static T? OptionalToken<T>(JsonElement value, FrozenDictionary<string, T> tokens) where T : struct =>
        value.ValueKind == JsonValueKind.Null ? null : Token(value, tokens);
    private static string Required(JsonElement value, int maximumBytes)
    {
        var text = Text(value, maximumBytes);
        Require(text.Length > 0);
        return text;
    }
    private static string? Optional(JsonElement value, int maximumBytes) => value.ValueKind == JsonValueKind.Null ? null : Required(value, maximumBytes);
    // Bounds are UTF-8 bytes; strings contain no control characters.
    private static string Text(JsonElement value, int maximumBytes)
    {
        Require(value.ValueKind == JsonValueKind.String);
        var text = value.GetString()!;
        Require(text.Length <= maximumBytes && Encoding.UTF8.GetByteCount(text) <= maximumBytes
            && text.AsSpan().IndexOfAnyInRange('\0', '\u001f') < 0 && text.AsSpan().IndexOfAnyInRange('\u007f', '\u009f') < 0);
        return text;
    }
    private static void Require(bool valid) => EngineArtifactFormat.Require(valid);

    // The payload spells enum members in lowercase words joined by the separator, as serde's snake_case and kebab-case do.
    private static FrozenDictionary<string, T> Tokens<T>(char separator) where T : struct, Enum =>
        Enum.GetValues<T>().ToFrozenDictionary(value =>
        {
            var name = value.ToString();
            var token = new StringBuilder(name.Length + 4);
            for (var i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsAsciiLetterUpper(name[i])) token.Append(separator);
                token.Append(char.ToLowerInvariant(name[i]));
            }
            return token.ToString();
        }, StringComparer.Ordinal);

    /// <summary>The exact field set of one payload object; <see cref="Read"/> returns the values in declaration order.</summary>
    private sealed class Shape
    {
        private readonly FrozenDictionary<string, int> _fields;
        public Shape(params string[] fields) => _fields = fields.Select((name, i) => (name, i)).ToFrozenDictionary(x => x.name, x => x.i, StringComparer.Ordinal);

        public JsonElement[] Read(JsonElement value)
        {
            Require(value.ValueKind == JsonValueKind.Object);
            var result = new JsonElement[_fields.Count];
            var seen = 0UL;
            foreach (var property in value.EnumerateObject())
            {
                Require(_fields.TryGetValue(property.Name, out var i) && (seen & (1UL << i)) == 0);
                seen |= 1UL << i;
                result[i] = property.Value;
            }
            Require(seen == (1UL << _fields.Count) - 1);
            return result;
        }
    }
}
