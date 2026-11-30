using System.Text.Json.Serialization;
using MessagePack;

namespace Corfedo.Contracts.Search;

// A repository is addressed by exactly one of its identifier, its canonical name (forge host with port and path prefix, "/",
// current name) or a current name that exactly one authorized repository has. Names compare case-insensitively as whole strings.
// Revision is a full commit SHA or a unique hexadecimal prefix of at least 7 characters; omitted means the serving build.
[MessagePackObject]
public sealed record CodeRepositoryAddress
{
    [Key(0)] public string? Repository { get; init; }
    [Key(1)] public string? Revision { get; init; }
    [Key(2)] public long? RepositoryId { get; init; }
}
public static class CodeRepositoryName
{
    // The forge origin without scheme or trailing slash (host, port and path prefix), "/", the current name.
    public static string Canonical(string forgeOrigin, string name)
    {
        var scheme = forgeOrigin.IndexOf("://", StringComparison.Ordinal);
        return forgeOrigin[(scheme < 0 ? 0 : scheme + 3)..].TrimEnd('/') + "/" + name;
    }
}
// The repository is addressed as in CodeRepositoryAddress. Path is repository-relative and "/"-separated, as validated by CodeReadPath.Valid.
[MessagePackObject]
public sealed record CodeFileAddress
{
    [Key(0)] public string? Repository { get; init; }
    [Key(1)] public required string Path { get; init; }
    [Key(2)] public string? Revision { get; init; }
    [Key(3)] public long? RepositoryId { get; init; }
}
// One-based inclusive lines; an empty range has End = Start - 1.
[MessagePackObject]
public sealed record CodeLineRange { [Key(0)] public required uint Start { get; init; } [Key(1)] public required uint End { get; init; } }
// A requested line range: an omitted End reads to the file end, and an End past the file is the file end.
[MessagePackObject]
public sealed record CodeLineSelection { [Key(0)] public required uint Start { get; init; } [Key(1)] public uint? End { get; init; } }
// Half-open UTF-8 byte offsets.
[MessagePackObject]
public sealed record CodeByteRange { [Key(0)] public required ulong Start { get; init; } [Key(1)] public required ulong End { get; init; } }
// The resolved repository of a result: its canonical name, stable identifier and full commit SHA.
[MessagePackObject]
public sealed record CodeSourceRevision
{
    [Key(0)] public required string Repository { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(1)] public required long RepositoryId { get; init; }
    [Key(2)] public required string Revision { get; init; }
}
