using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Setup;

/// <summary>
/// Creates the installation row and the installation's system actor, which audits deployment changes and invokes setup operations. Idempotent;
/// <c>migrate</c> runs it with the deployment credential after the schema is current. Setup creates the first workspace.
/// </summary>
public static class InstallationInitialization
{
    public static async Task EnsureAsync(CorfedoDbContext db, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE system.installation IN EXCLUSIVE MODE", cancellationToken);
        if (!await db.Installations.AnyAsync(cancellationToken)) db.Installations.Add(new Installation());
        if (!await db.Actors.AnyAsync(x => x.Kind == ActorKind.System, cancellationToken))
            db.Actors.Add(new Actor { ActorId = Guid.NewGuid(), Kind = ActorKind.System });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
