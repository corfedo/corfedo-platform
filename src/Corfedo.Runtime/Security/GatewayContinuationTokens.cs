using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Search;

namespace Corfedo.Runtime.Security;

// A kind's value is never reused, so a token of a removed kind is recognized as one.
public enum ReadContinuationKind : byte { Search = 1, FileSymbols = 2, DirectoryTree = 3, AuditEvents = 6, Usages = 7 }

public sealed record ReadContinuation
{
    public required ReadContinuationKind Kind { get; init; }
    public required DateTimeOffset IssuedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required byte[] IntentHash { get; init; }
    public required byte[] Position { get; init; }
}

/// <summary>
/// Stateless positions authenticated with a rotating key and bound to tenant, actor and opaque invocation continuity. An authentic token
/// of a kind that no longer exists answers as expired, like a token past its lifetime.
/// </summary>
public sealed class GatewayContinuationTokens(SecretEncryption keys, Corfedo.Runtime.Execution.InvocationContext invocation)
{
    private const byte Version = 1;
    private const int MacBytes = 32;
    // Tree and symbol positions prefix the engine cursor with a 16-byte build ID.
    public const int MaximumPositionBytes = CodeReadLimits.MaximumCursorBytes + 16;
    public const int LifetimeSeconds = 900;
    private const int MaximumBytes = 3 + 128 + 16 + 32 + MaximumPositionBytes + MacBytes;
    public const int MaximumTokenCharacters = (MaximumBytes + 2) / 3 * 4;

    public string Create(ReadContinuation value)
    {
        var caller = invocation.Authority;
        caller.Validate();
        if (!Valid(value)) throw Invalid();
        var keyId = keys.ActiveKeyId;
        var headerBytes = 3 + keyId.Length + 16 + 32 + value.Position.Length;
        var token = new byte[headerBytes + MacBytes];
        token[0] = Version;
        token[1] = (byte)value.Kind;
        token[2] = (byte)keyId.Length;
        Encoding.ASCII.GetBytes(keyId, token.AsSpan(3, keyId.Length));
        var payload = token.AsSpan(3 + keyId.Length);
        BinaryPrimitives.WriteInt64BigEndian(payload, value.IssuedAt.UtcTicks);
        BinaryPrimitives.WriteInt64BigEndian(payload[8..], value.ExpiresAt.UtcTicks);
        value.IntentHash.CopyTo(payload[16..]);
        value.Position.CopyTo(payload[48..]);
        Authenticate(keyId, token.AsSpan(0, headerBytes), caller).CopyTo(token.AsSpan(headerBytes));
        return Encode(token);
    }

    public ReadContinuation Validate(string token, DateTimeOffset now)
    {
        var caller = invocation.Authority;
        caller.Validate();
        if (string.IsNullOrEmpty(token) || token.Length > MaximumTokenCharacters
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) throw Invalid();
        var encoded = token.Replace('-', '+').Replace('_', '/');
        encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
        Span<byte> bytes = stackalloc byte[MaximumBytes];
        if (!Convert.TryFromBase64String(encoded, bytes, out var written) || written < 85
            || bytes[0] != Version || bytes[2] is < 1 or > 128 || written <= 3 + bytes[2] + 48 + MacBytes) throw Invalid();
        var keyId = Encoding.ASCII.GetString(bytes.Slice(3, bytes[2]));
        if (keyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw Invalid();
        var headerBytes = written - MacBytes;
        byte[] expected;
        try
        {
            expected = Authenticate(keyId, bytes[..headerBytes], caller);
        }
        catch (CryptographicException)
        {
            throw Invalid();
        }

        if (!CryptographicOperations.FixedTimeEquals(expected, bytes.Slice(headerBytes, MacBytes))
            || Encode(bytes[..written]) != token) throw Invalid();
        var payload = bytes.Slice(3 + bytes[2], headerBytes - 3 - bytes[2]);
        var issued = BinaryPrimitives.ReadInt64BigEndian(payload);
        var expires = BinaryPrimitives.ReadInt64BigEndian(payload[8..]);
        if (issued < DateTimeOffset.MinValue.UtcTicks || expires > DateTimeOffset.MaxValue.UtcTicks || expires <= issued)
            throw Invalid();
        if (!Enum.IsDefined((ReadContinuationKind)bytes[1])) throw Expired();
        var value = new ReadContinuation
        {
            Kind = (ReadContinuationKind)bytes[1],
            IssuedAt = new(issued, TimeSpan.Zero),
            ExpiresAt = new(expires, TimeSpan.Zero),
            IntentHash = payload.Slice(16, 32).ToArray(),
            Position = payload[48..].ToArray()
        };
        if (!Valid(value)) throw Invalid();
        if (value.ExpiresAt <= now) throw Expired();
        return value;
    }

    private static bool Valid(ReadContinuation value) => Enum.IsDefined(value.Kind)
        && value.IntentHash.Length == 32 && value.Position.Length is > 0 and <= MaximumPositionBytes
        && value.ExpiresAt > value.IssuedAt && value.ExpiresAt - value.IssuedAt <= TimeSpan.FromSeconds(LifetimeSeconds);

    private byte[] Authenticate(string keyId, ReadOnlySpan<byte> header, InvocationAuthority caller)
    {
        Span<byte> input = stackalloc byte[header.Length + 80];
        header.CopyTo(input);
        caller.TenantId.TryWriteBytes(input.Slice(header.Length, 16), bigEndian: true, out _);
        caller.ActorId.TryWriteBytes(input.Slice(header.Length + 16, 16), bigEndian: true, out _);
        caller.ContinuityId.TryWriteBytes(input.Slice(header.Length + 32, 16), bigEndian: true, out _);
        SelectionDigest(caller.Selection).CopyTo(input[(header.Length + 48)..]);
        return keys.ContinuationMac(keyId, input);
    }

    private static byte[] SelectionDigest(ResourceSelection selection)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> value = stackalloc byte[8];
        var repositories = selection.Repositories;
        BinaryPrimitives.WriteInt32BigEndian(value, (int)repositories.Mode);
        BinaryPrimitives.WriteInt32BigEndian(value[4..], repositories.Ids.Count);
        hash.AppendData(value);
        foreach (var id in repositories.Ids)
        {
            BinaryPrimitives.WriteInt64BigEndian(value, id);
            hash.AppendData(value);
        }

        return hash.GetHashAndReset();
    }

    private static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static OperationFailure Invalid() => new(FailureCode.InvalidArgument, "Invalid read continuation.");
    private static OperationFailure Expired() => new(FailureCode.ContinuationExpired, "The read continuation has expired. Start a new request.");
}
