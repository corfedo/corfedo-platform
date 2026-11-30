using System.Security.Cryptography;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Providers.Connectivity;

internal static class ProviderCredentials
{
    /// <summary>Stores a credential as a tenant secret envelope whose purpose names its kind.</summary>
    public static Guid Add(SecretStorage secrets, Guid tenantId, AiProviderCredential credential)
    {
        var plaintext = AiProviderCredential.Serialize(credential);
        try { return secrets.AddTenant(tenantId, AiProviderCredential.SecretPurpose(credential.Kind), plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <summary>
    /// Reads a provider connection and its credential envelope in one statement, so a concurrent credential change yields either the old or
    /// the new credential and never a connection whose envelope is already deleted. Null when the connection does not exist or is deleted.
    /// </summary>
    public static async Task<(AiProviderConnection Connection, StoredProviderCredential Credential)?> ReadAsync(CorfedoDbContext db, SecretEncryption encryption,
        Guid id, CancellationToken cancellationToken)
    {
        var row = await (from provider in db.AiProviderConnections.AsNoTracking()
                         join secret in db.SecretEnvelopes.AsNoTracking() on provider.CredentialRef equals (Guid?)secret.SecretId
                         where provider.ProviderConnectionId == id
                         select new { provider, secret }).SingleOrDefaultAsync(cancellationToken);
        if (row is null) return null;
        var envelope = row.secret;
        var purpose = AiProviderCredential.SecretPurpose(row.provider.CredentialKind);
        if (envelope.Purpose != purpose) throw new InvalidOperationException("A provider credential envelope has another kind's purpose.");
        var plaintext = encryption.Decrypt(envelope.SecretId, envelope.TenantId, purpose,
            new() { KeyId = envelope.KeyId, Nonce = envelope.Nonce, Ciphertext = envelope.Ciphertext, Tag = envelope.Tag });
        try
        {
            var credential = AiProviderCredential.Deserialize(plaintext);
            return credential.Kind == row.provider.CredentialKind ? (row.provider, new StoredProviderCredential { Id = envelope.SecretId, Credential = credential })
                : throw new InvalidOperationException("A provider credential does not match its connection's credential kind.");
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}
