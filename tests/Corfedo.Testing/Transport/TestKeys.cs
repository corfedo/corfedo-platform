using System.Security.Cryptography;

namespace Corfedo.Testing.Transport;

/// <summary>Immutable default RSA material with a separately owned handle for each fixture.</summary>
public static class TestKeys
{
    private static readonly Lazy<byte[]> PrivateKey = new(() =>
    {
        using var key = RSA.Create(2048);
        return key.ExportPkcs8PrivateKey();
    });

    public static RSA CreateRsa()
    {
        var key = RSA.Create();
        key.ImportPkcs8PrivateKey(PrivateKey.Value, out _);
        return key;
    }
}
