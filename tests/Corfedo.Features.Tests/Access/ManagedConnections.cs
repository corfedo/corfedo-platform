using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Access;

/// <summary>
/// Applies managed connections as the command does, with the request check the invoker applies first: the workspace lookup over the test's
/// unbound context, then the change in a context bound to that workspace.
/// </summary>
internal static class ManagedConnections
{
    public static async Task<ManagedConnectionsResult> ApplyAsync(CorfedoDbContext db, SecretEncryption encryption,
        ManagedConnectionsConfiguration configuration, IReadOnlyDictionary<string, byte[]> clientSecrets, CancellationToken cancellationToken)
    {
        var tenant = await new ResolveManagedConnectionsWorkspaceHandler(db).Handle(new(), cancellationToken);
        var request = new ApplyManagedSignInConnections { TenantId = tenant, Configuration = configuration, ClientSecrets = clientSecrets };
        request.Validate();
        await using var bound = new CorfedoDbContext(ProductDatabaseOptions.Create(db.Database.GetConnectionString()!),
            new() { Kind = DatabaseAccessKind.System, TenantId = tenant });
        return await new ApplyManagedSignInConnectionsHandler(bound, new SecretStorage(bound, encryption), new AuditLog(TimeProvider.System), TimeProvider.System)
            .Handle(request, cancellationToken);
    }
}
