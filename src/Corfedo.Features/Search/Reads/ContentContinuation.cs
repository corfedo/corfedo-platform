using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Execution;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Search.Reads;

internal static class ContentContinuation
{
    // The intent binds the address as requested; the position carries the build of the first page (see Pinned).
    public static byte[] Hash(ReadContinuationKind kind, ResolvedCodeAddress address, string? revision, int pageSize,
        string? path = null, string? directory = null)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("Corfedo.Content.Intent.v3");
        writer.Write((byte)kind);
        writer.Write(address.RepositoryId);
        writer.Write(revision ?? "");
        writer.Write(pageSize);
        writer.Write(path ?? "");
        writer.Write(directory ?? "");
        writer.Flush();
        return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }

    public static void RequireMatch(ReadContinuation value, ReadContinuationKind kind, byte[] hash)
    {
        if (value.Kind != kind) throw new OperationFailure(FailureCode.InvalidArgument, "The continuation belongs to another read operation.");
        SearchIntent.RequireMatch(value.IntentHash, hash);
    }

    // Tree and symbol positions prefix the engine cursor with the build of the first page. The next page reads that build while
    // it is serving or retained and is stale afterwards, so the token lifetime is not shortened to the build's retention.
    public static ReadContinuation NextPinned(ReadContinuationKind kind, byte[] hash, Guid build, byte[] cursor, DateTimeOffset admitted,
        ReadContinuation? previous)
    {
        var position = new byte[16 + cursor.Length];
        build.TryWriteBytes(position, bigEndian: true, out _);
        cursor.CopyTo(position, 16);
        var issued = previous?.IssuedAt ?? admitted;
        return new() { Kind = kind, IntentHash = hash, Position = position, IssuedAt = issued,
            ExpiresAt = previous?.ExpiresAt ?? issued.AddSeconds(GatewayContinuationTokens.LifetimeSeconds) };
    }

    public static (Guid Build, byte[] Cursor) Pinned(ReadContinuation value)
    {
        if (value.Position.Length <= 16) throw new OperationFailure(FailureCode.InvalidArgument, "Invalid read continuation.");
        var build = new Guid(value.Position.AsSpan(0, 16), bigEndian: true);
        if (build == Guid.Empty) throw new OperationFailure(FailureCode.InvalidArgument, "Invalid read continuation.");
        return (build, value.Position[16..]);
    }

    public static ReadContinuation Next(ReadContinuationKind kind, byte[] hash, byte[] position, PreparedCodeRead read, ReadContinuation? previous)
    {
        var issued = previous?.IssuedAt ?? read.AdmittedAt;
        var expires = previous?.ExpiresAt ?? issued.AddSeconds(GatewayContinuationTokens.LifetimeSeconds);
        return new() { Kind = kind, IntentHash = hash, Position = position, IssuedAt = issued,
            ExpiresAt = read.ExpiresAt < expires ? read.ExpiresAt : expires };
    }
}
