using System.Buffers.Binary;
using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;

namespace Corfedo.Testing.Search;

/// <summary>
/// Signs a continuation token with a kind byte that <see cref="ReadContinuationKind"/> no longer defines, as tokens issued before a kind
/// was removed carry, by the layout and binding of <see cref="GatewayContinuationTokens"/>.
/// </summary>
public static class ContinuationTokenKinds
{
    public static string WithKind(SecretEncryption keys, InvocationAuthority caller, string token, byte kind)
    {
        var encoded = token.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
        bytes[1] = kind;
        var keyId = System.Text.Encoding.ASCII.GetString(bytes, 3, bytes[2]);
        var header = bytes.AsSpan(0, bytes.Length - 32);
        var input = new byte[header.Length + 80];
        header.CopyTo(input);
        caller.TenantId.TryWriteBytes(input.AsSpan(header.Length, 16), bigEndian: true, out _);
        caller.ActorId.TryWriteBytes(input.AsSpan(header.Length + 16, 16), bigEndian: true, out _);
        caller.ContinuityId.TryWriteBytes(input.AsSpan(header.Length + 32, 16), bigEndian: true, out _);
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            Span<byte> value = stackalloc byte[8];
            var repositories = caller.Selection.Repositories;
            BinaryPrimitives.WriteInt32BigEndian(value, (int)repositories.Mode);
            BinaryPrimitives.WriteInt32BigEndian(value[4..], repositories.Ids.Count);
            hash.AppendData(value);
            foreach (var id in repositories.Ids)
            {
                BinaryPrimitives.WriteInt64BigEndian(value, id);
                hash.AppendData(value);
            }
            hash.GetHashAndReset().CopyTo(input, header.Length + 48);
        }
        keys.ContinuationMac(keyId, input).CopyTo(bytes, bytes.Length - 32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
