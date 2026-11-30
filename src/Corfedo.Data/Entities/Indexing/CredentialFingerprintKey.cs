namespace Corfedo.Data.Entities.Indexing;

/// <summary>
/// The workspace's key for credential fingerprints: a 32-byte tenant secret envelope that every build assignment carries to the
/// indexer. Created with the workspace's first build claim.
/// </summary>
public sealed class CredentialFingerprintKey
{
    public Guid TenantId { get; set; }
    public Guid SecretId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
