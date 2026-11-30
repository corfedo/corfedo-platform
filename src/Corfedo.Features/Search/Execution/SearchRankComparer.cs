using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// Engine order: every result carries an order key whose bytes compare, as unsigned bytes, like its rank in its projection.
/// The engine defines the layout, so the gateway merges and continues the results of every node by their keys alone.
/// </summary>
public sealed class SearchRankComparer : IComparer<ByteString>
{
    // Engine order keys are at most 29 bytes.
    public const int MaximumKeyBytes = 64;
    public static SearchRankComparer Instance { get; } = new();
    public int Compare(ByteString? left, ByteString? right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return left.Span.SequenceCompareTo(right.Span);
    }
    internal static ByteString Position(SearchResult result) => result.ResultCase switch
    {
        SearchResult.ResultOneofCase.File => result.File.Order,
        SearchResult.ResultOneofCase.Repository => result.Repository.Order,
        _ => throw new ArgumentException("Missing search result.")
    };
    internal static ulong Repository(SearchResult result) => result.ResultCase switch
    {
        SearchResult.ResultOneofCase.File => result.File.Position.RepositoryId,
        SearchResult.ResultOneofCase.Repository => result.Repository.RepositoryId,
        _ => throw new ArgumentException("Missing search result.")
    };
    // The engine checks a key's layout; the gateway only bounds it.
    internal static bool Valid(ByteString position) => position.Length is > 0 and <= MaximumKeyBytes;
    // The repository a key names: the position's repository of a file-match, file-name or usage key, the repository of a repository
    // key; null for a key of another layout.
    internal static ulong? Repository(ByteString key) => key.Length switch
    {
        29 when key[0] is 1 or 2 => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(key.Span[13..]),
        9 when key[0] == 3 => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(key.Span[1..]),
        17 when key[0] == 4 => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(key.Span[1..]),
        _ => null
    };
    // The key before every result of a projection: its projection byte and zeros, a position in repository 0, which no repository has.
    internal static ByteString Start(byte projection) =>
        ByteString.CopyFrom([projection, .. new byte[projection switch { 1 or 2 => 28, 3 => 8, _ => 16 }]]);
    // The layout of the projection's keys: the projection byte, then 28 bytes for file matches (1) and file names (2) and the
    // 8-byte repository ID for repositories (3).
    internal static bool Layout(ByteString position, SearchResultType projection) => projection switch
    {
        SearchResultType.FileMatch => position.Length == 29 && position[0] == 1,
        SearchResultType.FileName => position.Length == 29 && position[0] == 2,
        SearchResultType.Repository => position.Length == 9 && position[0] == 3,
        _ => false
    };
}
