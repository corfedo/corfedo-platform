using System.Security.Cryptography;

namespace Corfedo.Runtime.Security;

public static class SecretKeyDirectory
{
    public static SecretEncryption Load(string directory)
    {
        var active = File.ReadAllText(Path.Combine(directory, "active-key")).Trim();
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.key", SearchOption.TopDirectoryOnly))
                keys.Add(Path.GetFileNameWithoutExtension(path), File.ReadAllBytes(path));
            return new SecretEncryption(active, keys);
        }
        finally
        {
            foreach (var key in keys.Values) CryptographicOperations.ZeroMemory(key);
        }
    }
}
