using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.SignIn;

/// <summary>
/// A user's directory name is the first non-empty identity-provider name of their identities, ordered by issuer and subject.
/// It is stored on each membership, so tenant directories search names without reading identity-provider data.
/// </summary>
public static class MemberNames
{
    /// <summary>Resolves the user's name from their stored identities and the identities tracked in this context, including unsaved
    /// changes.</summary>
    public static async Task<string?> UserAsync(CorfedoDbContext db, Guid actorId, CancellationToken cancellationToken)
    {
        await db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).Where(x => x.ActorId == actorId).LoadAsync(cancellationToken);
        return db.ExternalIdentities.Local.Where(x => x.ActorId == actorId && !string.IsNullOrEmpty(x.DisplayName))
            .OrderBy(x => x.Issuer, StringComparer.Ordinal).ThenBy(x => x.Subject, StringComparer.Ordinal).Select(x => x.DisplayName).FirstOrDefault();
    }

    /// <summary>
    /// Stores the user's resolved name on every membership whose name differs, including removed ones that history still names; a membership
    /// a directory manages keeps the directory's name.
    /// </summary>
    public static async Task RefreshUserAsync(CorfedoDbContext db, Guid actorId, CancellationToken cancellationToken)
    {
        var name = await UserAsync(db, actorId, cancellationToken);
        await db.AcrossTenants(db.Memberships).IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion])
            .Where(x => x.ActorId == actorId && x.SourceDirectoryId == null && x.DisplayName != name)
            .ExecuteUpdateAsync(x => x.SetProperty(m => m.DisplayName, name), cancellationToken);
    }
}
