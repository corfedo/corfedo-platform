using Corfedo.Data.Entities.Catalog;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Execution;

namespace Corfedo.Features.Sources.Forge;

public sealed record GitHubAppCredential : ForgeCredential
{
    public required long AppId { get; init; }
    public required long InstallationId { get; init; }
    public required string PrivateKeyPem { get; init; }
    public override string ToString() => "GitHubAppCredential { [redacted] }";

    public void Validate()
    {
        using var key = OpenKey();
    }

    internal string CreateJwt(DateTimeOffset now)
    {
        using var key = OpenKey();
        var header = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new {
            iat = now.AddSeconds(-60).ToUnixTimeSeconds(), exp = now.AddMinutes(5).ToUnixTimeSeconds(),
            iss = AppId.ToString(CultureInfo.InvariantCulture) }));
        var signed = header + "." + payload;
        return signed + "." + Encode(key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private RSA OpenKey()
    {
        if (AppId <= 0 || InstallationId <= 0 || PrivateKeyPem is null || PrivateKeyPem.Length is < 1 or > 16384)
            throw InvalidCredential();
        var key = RSA.Create();
        try
        {
            key.ImportFromPem(PrivateKeyPem);
            if (key.KeySize is < 2048 or > 4096) throw InvalidCredential();
            // A public-only PEM must not pass credential provisioning.
            _ = key.SignData("Corfedo credential validation"u8, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return key;
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException or OperationFailure)
        {
            key.Dispose();
            throw InvalidCredential();
        }
    }
    private static OperationFailure InvalidCredential() =>
        new(FailureCode.InvalidArgument, "A GitHub App ID, installation ID and RSA private key (2048–4096 bits) are required.");
    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed record GitHubInstallationToken
{
    public required string Value { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    /// <summary>The repositories the token is scoped to; none for a metadata token.</summary>
    public IReadOnlyList<long> RepositoryIds { get; init; } = [];
    public override string ToString() => "GitHubInstallationToken { [redacted] }";
}

public sealed record GitHubRepository
{
    public required long ExternalRepositoryId { get; init; }
    /// <summary>The node ID in GitHub's current global ID format.</summary>
    public required string GlobalId { get; init; }
    public required string FullName { get; init; }
    public required string CloneUrl { get; init; }
    public required bool Archived { get; init; }
    public required bool Disabled { get; init; }
    public required bool Fork { get; init; }
    public required RepositoryVisibility Visibility { get; init; }
}

public sealed record GitHubRepositoryPage
{
    public required IReadOnlyList<GitHubRepository> Repositories { get; init; }
    public required bool HasMore { get; init; }
}

public sealed record ResolvedGitHubRevision
{
    public required GitHubRepository Repository { get; init; }
    public required string Commit { get; init; }
}
