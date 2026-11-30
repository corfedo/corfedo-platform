using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Runtime.Security;

/// <summary>Stages encrypted envelopes in the caller's context; the caller owns authorization and commit.</summary>
public sealed class SecretStorage(CorfedoDbContext db, SecretEncryption encryption)
{
    /// <summary>The purpose of sign-in connection client secrets, in either envelope table.</summary>
    public const string SignInPurpose = "oidc-client";

    public Guid AddInstallation(string purpose, ReadOnlySpan<byte> plaintext)
    {
        var id = Guid.NewGuid();
        var encrypted = encryption.Encrypt(id, null, purpose, plaintext);
        db.InstallationSecrets.Add(new()
        {
            SecretId = id,
            Purpose = purpose,
            KeyId = encrypted.KeyId,
            Nonce = encrypted.Nonce,
            Ciphertext = encrypted.Ciphertext,
            Tag = encrypted.Tag,
            CreatedAt = DateTimeOffset.UtcNow
        });
        return id;
    }

    public Guid AddTenant(Guid tenantId, string purpose, ReadOnlySpan<byte> plaintext)
    {
        var id = Guid.NewGuid();
        var encrypted = encryption.Encrypt(id, tenantId, purpose, plaintext);
        db.SecretEnvelopes.Add(new()
        {
            SecretId = id,
            TenantId = tenantId,
            Purpose = purpose,
            KeyId = encrypted.KeyId,
            Nonce = encrypted.Nonce,
            Ciphertext = encrypted.Ciphertext,
            Tag = encrypted.Tag,
            CreatedAt = DateTimeOffset.UtcNow
        });
        return id;
    }

    public Guid AddSignIn(Guid tenantId, ReadOnlySpan<byte> plaintext)
    {
        var id = Guid.NewGuid();
        var encrypted = encryption.Encrypt(id, tenantId, SignInPurpose, plaintext);
        db.SignInSecrets.Add(new()
        {
            SecretId = id,
            TenantId = tenantId,
            Purpose = SignInPurpose,
            KeyId = encrypted.KeyId,
            Nonce = encrypted.Nonce,
            Ciphertext = encrypted.Ciphertext,
            Tag = encrypted.Tag,
            CreatedAt = DateTimeOffset.UtcNow
        });
        return id;
    }

    public Guid AddVerification(Guid tenantId, string purpose, ReadOnlySpan<byte> plaintext)
    {
        var id = Guid.NewGuid();
        var encrypted = encryption.Encrypt(id, tenantId, purpose, plaintext);
        db.VerificationSecrets.Add(new()
        {
            SecretId = id,
            TenantId = tenantId,
            Purpose = purpose,
            KeyId = encrypted.KeyId,
            Nonce = encrypted.Nonce,
            Ciphertext = encrypted.Ciphertext,
            Tag = encrypted.Tag,
            CreatedAt = DateTimeOffset.UtcNow
        });
        return id;
    }

    /// <summary>Deletes a verification envelope in the caller's transaction; references to it must be removed first.</summary>
    public Task<int> DeleteVerificationAsync(Guid id, CancellationToken cancellationToken) =>
        db.VerificationSecrets.Where(x => x.SecretId == id).ExecuteDeleteAsync(cancellationToken);

    /// <summary>Deletes a sign-in envelope in the caller's transaction; references to it must be removed first.</summary>
    public Task<int> DeleteSignInAsync(Guid id, CancellationToken cancellationToken) =>
        db.SignInSecrets.Where(x => x.SecretId == id).ExecuteDeleteAsync(cancellationToken);

    /// <summary>Deletes an installation envelope in the caller's transaction; references to it must be removed first.</summary>
    public Task<int> DeleteInstallationAsync(Guid id, CancellationToken cancellationToken) =>
        db.InstallationSecrets.Where(x => x.SecretId == id).ExecuteDeleteAsync(cancellationToken);

    /// <summary>Deletes a tenant envelope in the caller's transaction; references to it must be removed first.</summary>
    public Task<int> DeleteTenantAsync(Guid id, CancellationToken cancellationToken) =>
        db.SecretEnvelopes.Where(x => x.SecretId == id).ExecuteDeleteAsync(cancellationToken);

    public async Task<byte[]> ReadInstallationAsync(Guid id, string purpose, CancellationToken cancellationToken)
    {
        var secret = await db.InstallationSecrets.AsNoTracking().SingleAsync(x => x.SecretId == id && x.Purpose == purpose, cancellationToken);
        return encryption.Decrypt(secret.SecretId, null, secret.Purpose,
            new()
            {
                KeyId = secret.KeyId,
                Nonce = secret.Nonce,
                Ciphertext = secret.Ciphertext,
                Tag = secret.Tag
            });
    }

    public async Task<byte[]> ReadTenantAsync(Guid id, string purpose, CancellationToken cancellationToken)
    {
        var secret = await db.SecretEnvelopes.AsNoTracking().SingleAsync(x => x.SecretId == id && x.Purpose == purpose, cancellationToken);
        return encryption.Decrypt(secret.SecretId, secret.TenantId, secret.Purpose,
            new()
            {
                KeyId = secret.KeyId,
                Nonce = secret.Nonce,
                Ciphertext = secret.Ciphertext,
                Tag = secret.Tag
            });
    }

    public async Task<byte[]> ReadVerificationAsync(Guid id, string purpose, CancellationToken cancellationToken)
    {
        var secret = await db.VerificationSecrets.AsNoTracking().SingleAsync(x => x.SecretId == id && x.Purpose == purpose, cancellationToken);
        return encryption.Decrypt(secret.SecretId, secret.TenantId, secret.Purpose,
            new()
            {
                KeyId = secret.KeyId,
                Nonce = secret.Nonce,
                Ciphertext = secret.Ciphertext,
                Tag = secret.Tag
            });
    }
}
