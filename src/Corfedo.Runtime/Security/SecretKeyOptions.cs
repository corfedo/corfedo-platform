using Corfedo.Contracts.Configuration;

namespace Corfedo.Runtime.Security;

/// <summary>The product secret keys (<c>Secrets</c>): the directory with the key files and the <c>active-key</c> pointer.</summary>
public sealed record SecretKeyOptions : ISettings
{
    public static string Section => "Secrets";

    public string KeyDirectory { get; init; } = "";

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(KeyDirectory))
            throw new InvalidOperationException("Secrets:KeyDirectory is required.");
    }
}
