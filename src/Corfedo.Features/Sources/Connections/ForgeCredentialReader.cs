using System.Security.Cryptography;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Sources.Connections;

public static class ForgeCredentialReader
{
    public static async Task<ForgeCredential> ReadAsync(SecretStorage secrets, IForgeAdapter adapter, ForgeConnection connection, CancellationToken cancellationToken)
    {
        var plaintext = await secrets.ReadTenantAsync(connection.CredentialRef, ForgeCredentialKinds.SecretPurpose(connection.CredentialKind), cancellationToken);
        try
        {
            return adapter.Decode(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
