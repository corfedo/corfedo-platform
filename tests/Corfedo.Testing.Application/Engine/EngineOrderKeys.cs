using System.Buffers.Binary;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;

namespace Corfedo.Testing.Application.Engine;

/// <summary>
/// Order keys in the engine's layout (corfedo-search `order.rs`), for fake engine pages: the projection byte, then big-endian
/// fields, with relevance stored as <c>long.MaxValue - relevance</c> so that higher relevance sorts first.
/// </summary>
public static class EngineOrderKeys
{
    // The projection bytes of the keys this helper builds. 6 is the engine's tally key, which this helper does not build.
    public const byte FileMatch = 1, FileName = 2, Repository = 3, Usage = 4, Symbol = 5, Module = 7;

    public static ByteString File(long relevance, FilePosition file, uint moduleRank = 0, byte projection = FileMatch)
    {
        var key = new byte[1 + 8 + 4 + 16];
        key[0] = projection;
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(1), Inverted(relevance));
        BinaryPrimitives.WriteUInt32BigEndian(key.AsSpan(9), moduleRank);
        Position(key.AsSpan(13), file);
        return ByteString.CopyFrom(key);
    }

    public static ByteString File(SearchResultType type, long relevance, FilePosition file, uint moduleRank = 0) =>
        File(relevance, file, moduleRank, type == SearchResultType.FileName ? FileName : FileMatch);

    public static ByteString Repositories(ulong repositoryId)
    {
        var key = new byte[9];
        key[0] = Repository;
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(1), repositoryId);
        return ByteString.CopyFrom(key);
    }

    public static ByteString Uses(FilePosition file)
    {
        var key = new byte[17];
        key[0] = Usage;
        Position(key.AsSpan(1), file);
        return ByteString.CopyFrom(key);
    }

    public static ByteString Declaration(long relevance, FilePosition file, uint symbolOrdinal)
    {
        var key = new byte[1 + 8 + 16 + 4];
        key[0] = Symbol;
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(1), Inverted(relevance));
        Position(key.AsSpan(9), file);
        BinaryPrimitives.WriteUInt32BigEndian(key.AsSpan(25), symbolOrdinal);
        return ByteString.CopyFrom(key);
    }

    // A module key of RankModules: byte 7, the score in 4 bytes ordered so that a higher score sorts first, the repository ID, then the
    // directory's UTF-8 bytes.
    public static ByteString Modules(float score, ulong repositoryId, string directory)
    {
        var bits = BitConverter.SingleToUInt32Bits(score);
        var ordered = (bits & 0x8000_0000) != 0 ? ~bits : bits | 0x8000_0000;
        var path = System.Text.Encoding.UTF8.GetBytes(directory);
        var key = new byte[1 + 4 + 8 + path.Length];
        key[0] = Module;
        BinaryPrimitives.WriteUInt32BigEndian(key.AsSpan(1), ~ordered);
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(5), repositoryId);
        path.CopyTo(key.AsSpan(13));
        return ByteString.CopyFrom(key);
    }

    // The file position a file or usage key ends with.
    public static FilePosition PositionOf(ByteString key)
    {
        var bytes = key.Span[^16..];
        return new() { RepositoryId = BinaryPrimitives.ReadUInt64BigEndian(bytes), Partition = BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]),
            FileOrdinal = BinaryPrimitives.ReadUInt32BigEndian(bytes[12..]) };
    }

    // The relevance of a file key.
    public static long RelevanceOf(ByteString key) => long.MaxValue - (long)BinaryPrimitives.ReadUInt64BigEndian(key.Span[1..]);

    // The module rank of a file key.
    public static uint ModuleRankOf(ByteString key) => BinaryPrimitives.ReadUInt32BigEndian(key.Span[9..]);

    private static ulong Inverted(long relevance) => (ulong)(long.MaxValue - Math.Max(0, relevance));

    private static void Position(Span<byte> key, FilePosition file)
    {
        BinaryPrimitives.WriteUInt64BigEndian(key, file.RepositoryId);
        BinaryPrimitives.WriteUInt32BigEndian(key[8..], file.Partition);
        BinaryPrimitives.WriteUInt32BigEndian(key[12..], file.FileOrdinal);
    }
}
