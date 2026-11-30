using System.Security.Cryptography;
using System.Text;

namespace Corfedo.Runtime.Security;

public sealed record EncryptedSecret
{
    public required string KeyId { get; init; }
    public required byte[] Nonce { get; init; }
    public required byte[] Ciphertext { get; init; }
    public required byte[] Tag { get; init; }
}

/// <summary>AES-GCM authenticates the secret identifier, owner and purpose with its ciphertext.</summary>
public sealed class SecretEncryption : IDisposable
{
    private readonly Dictionary<string, byte[]> _keys;
    private readonly string _activeKey;
    internal string ActiveKeyId => _activeKey;
    private bool _disposed;

    public SecretEncryption(string activeKey, IReadOnlyDictionary<string, byte[]> keys)
    {
        if (keys.Count == 0 || !keys.ContainsKey(activeKey)
            || keys.Any(x => x.Value.Length != 32 || x.Key.Length is < 1 or > 128 || x.Key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            throw new ArgumentException("A configured active AES-256 key and valid key identifiers are required.");

        _activeKey = activeKey;
        _keys = keys.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal);
    }

    public EncryptedSecret Encrypt(Guid secretId, Guid? tenantId, string purpose, ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (plaintext.Length is < 1 or > 65536)
            throw new ArgumentException("Secret size must be 1–65536 bytes.");

        var associated = AssociatedData(secretId, tenantId, purpose, _activeKey);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_keys[_activeKey], 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associated);
        return new() { KeyId = _activeKey, Nonce = nonce, Ciphertext = ciphertext, Tag = tag };
    }

    public byte[] Decrypt(Guid secretId, Guid? tenantId, string purpose, EncryptedSecret secret)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_keys.TryGetValue(secret.KeyId, out var key))
            throw new CryptographicException("Secret encryption key is unavailable.");

        var plaintext = new byte[secret.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(secret.Nonce, secret.Ciphertext, secret.Tag, plaintext, AssociatedData(secretId, tenantId, purpose, secret.KeyId));
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    // Continuation signing uses a distinct HKDF-derived key; the installation encryption key is never used directly as an HMAC key.
    internal byte[] ContinuationMac(string keyId, ReadOnlySpan<byte> input)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_keys.TryGetValue(keyId, out var master))
            throw new CryptographicException("Continuation signing key is unavailable.");

        Span<byte> key = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, master, key, "Corfedo.KeyDerivation.v1"u8, "Corfedo.Gateway.Continuation.v1"u8);
        try
        {
            return HMACSHA256.HashData(key, input);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] AssociatedData(Guid secretId, Guid? tenantId, string purpose, string keyId)
    {
        if (secretId == Guid.Empty || tenantId == Guid.Empty || purpose.Length is < 1 or > 128
            || purpose.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            throw new ArgumentException("Secret identity, ownership and purpose must be explicit.");

        return Encoding.UTF8.GetBytes($"Corfedo.Secret.v1|{keyId}|{secretId:D}|{(tenantId.HasValue ? tenantId.Value.ToString("D") : "installation")}|{purpose}");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        foreach (var key in _keys.Values)
            CryptographicOperations.ZeroMemory(key);
    }
}
