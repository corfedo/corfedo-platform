using System.Buffers.Text;
using System.Security.Cryptography;

namespace Corfedo.Features.Access.Scim;

/// <summary>Directory bearer tokens: 32 random bytes, base64url without padding; a directory stores only their SHA-256 hash.</summary>
internal static class ScimCredentials
{
    private const int TokenBytes = 32;

    public static (string Token, byte[] Hash) Generate()
    {
        var secret = RandomNumberGenerator.GetBytes(TokenBytes);
        return (Base64Url.EncodeToString(secret), SHA256.HashData(secret));
    }

    /// <summary>The hash a presented token is looked up by; null when the value is not a token of this form.</summary>
    public static byte[]? Hash(ReadOnlySpan<char> token)
    {
        Span<byte> secret = stackalloc byte[TokenBytes + 3];
        return token.Length == 43 && Base64Url.TryDecodeFromChars(token, secret, out var written) && written == TokenBytes
            ? SHA256.HashData(secret[..TokenBytes]) : null;
    }
}
