using Corfedo.Data.Configuration;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    private void ValidateTrackedWrites()
    {
        ChangeTracker.DetectChanges();

        // Connection and consent transitions are trusted identity operations; their tenant audit entries accompany them.
        var oauthTenants = ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified)
            .Select(x => x.Entity switch
            {
                Entities.OAuth.ClientConnection c => (Guid?)c.TenantId,
                Entities.OAuth.ClientConsent c => c.TenantId,
                _ => null
            })
            .OfType<Guid>().ToHashSet();
        var audit = new AuditPairing(ChangeTracker);

        foreach (var entry in ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            var classification = entry.Metadata.ClassificationOf();
            if (classification == PersistenceClassification.FrameworkOwned)
                continue;

            if (entry.Entity is SearchHistoryEntry history && _accessKind == DatabaseAccessKind.Tenant && history.ActorId != _actorId)
                throw new InvalidOperationException("Search history belongs to the current actor.");

            // Every authority writer announces its change in its own transaction, whatever its scope. Tenant writers cannot announce another
            // tenant.
            if (entry.Entity is Entities.System.ChangeFeedEntry change)
            {
                if (entry.State != EntityState.Added)
                    throw new InvalidOperationException("Change feed rows are append-only.");
                if ((_accessKind == DatabaseAccessKind.Tenant && change.TenantId is not null && change.TenantId != _tenantId)
                    || change.TenantId == Guid.Empty || !Enum.IsDefined(change.Kind))
                    throw new InvalidOperationException("The database scope cannot announce this change.");
                continue;
            }

            // Changes and deletions of existing rows.
            if (entry.State != EntityState.Added)
            {
                if (!_loaded.Contains(entry.Entity))
                    throw new InvalidOperationException("Existing rows must be loaded in this operation before mutation.");
                if (entry.Metadata.FindAnnotation(PersistencePolicy.AppendOnly)?.Value is true)
                    throw new InvalidOperationException("Append-only data cannot be changed or deleted.");

                foreach (var property in entry.Properties.Where(p => p.Metadata.IsKey() || p.Metadata.Name == "TenantId"
                    || p.Metadata.FindAnnotation(PersistencePolicy.Immutable)?.Value is true))
                    if (property.IsModified || !(property.Metadata.GetValueComparer()?.Equals(property.OriginalValue, property.CurrentValue)
                        ?? Equals(property.OriginalValue, property.CurrentValue)))
                        throw new InvalidOperationException("Ownership and canonical identity are immutable.");

                if (entry.Entity is Entities.OAuth.ClientConnection && entry.Property(nameof(Entities.OAuth.ClientConnection.DpopJkt)) is var binding
                    && binding.OriginalValue is not null && binding.IsModified)
                    throw new InvalidOperationException("A committed proof-key binding is immutable.");

                // Once upload authority is granted, clearing it could incorrectly credit incoming bytes.
                if (entry.Entity is IndexBuildAttempt && entry.Property(nameof(IndexBuildAttempt.AssignedAt)) is var assignment
                    && assignment.OriginalValue is not null && assignment.IsModified)
                    throw new InvalidOperationException("Committed assignment authority is immutable.");

                foreach (var complex in entry.ComplexProperties)
                    if (complex.Metadata.FindAnnotation(PersistencePolicy.Immutable)?.Value is true && complex.IsModified)
                        throw new InvalidOperationException("Captured inputs are immutable.");
            }

            // The scope check of the row's classification.
            if (classification == PersistenceClassification.HistoricalAudit)
            {
                var written = entry.Entity switch
                {
                    AuditEvent row => row,
                    AuditEventReference reference => audit.EventOf(reference),
                    _ => throw new InvalidOperationException("Unknown audit row.")
                };
                if (!CanWriteAudit(written, audit, oauthTenants))
                    throw new InvalidOperationException("The database scope cannot write this audit entry.");
            }
            else if (classification == PersistenceClassification.TenantOwned)
            {
                var tenant = (Guid?)entry.Property("TenantId").CurrentValue;
                if (tenant is null && entry.Metadata.FindAnnotation(PersistencePolicy.DeploymentRows)?.Value is true)
                {
                    if (_accessKind is not (DatabaseAccessKind.System or DatabaseAccessKind.Migration) || _tenantId is not null)
                        throw new InvalidOperationException("Deployment rows require an unbound system operation.");
                }
                else
                {
                    if (tenant is null || tenant == Guid.Empty)
                        throw new InvalidOperationException("Tenant ownership must be explicit.");

                    var identityWritable = entry.Metadata.FindAnnotation(PersistencePolicy.IdentityWritable)?.Value is true;
                    if ((_accessKind == DatabaseAccessKind.Identity && !identityWritable)
                        || (_accessKind == DatabaseAccessKind.Tenant && tenant != _tenantId)
                        || (_accessKind == DatabaseAccessKind.System && _tenantId is not null && tenant != _tenantId))
                        throw new InvalidOperationException("The database scope cannot write this tenant's data.");
                }
            }
            else if (classification == PersistenceClassification.InstallationIdentity)
            {
                var serviceAccountInsert = _accessKind == DatabaseAccessKind.Tenant && entry.State == EntityState.Added
                    && entry.Entity is Entities.Identity.Actor
                    {
                        Kind: Entities.Identity.ActorKind.ServiceAccount,
                        State: Entities.Identity.ActorState.Active
                    } actor
                    && ChangeTracker.Entries<Entities.Identity.ServiceAccount>().Any(x => x.State == EntityState.Added
                        && x.Entity.ActorId == actor.ActorId && x.Entity.TenantId == _tenantId)
                    && ChangeTracker.Entries<Entities.Identity.TenantMembership>().Any(x => x.State == EntityState.Added
                        && x.Entity.ActorId == actor.ActorId && x.Entity.TenantId == _tenantId);

                // Member removal ends the member's sessions on its workspace: revocation only, of an unrevoked session of this tenant.
                var sessionRevocation = _accessKind == DatabaseAccessKind.Tenant && entry.State == EntityState.Modified
                    && entry.Entity is Entities.Identity.AuthenticationSession { RevokedAt: not null } session
                    && session.TenantId == _tenantId
                    && entry.Property(nameof(Entities.Identity.AuthenticationSession.RevokedAt)).OriginalValue is null
                    && entry.Properties.Where(x => x.IsModified).All(x =>
                        x.Metadata.Name is nameof(Entities.Identity.AuthenticationSession.RevokedAt)
                            or nameof(Entities.Identity.AuthenticationSession.Revision));

                // Workspace admission records the membership's credential revision on a session of this tenant that records none.
                var sessionCredentialRevision = _accessKind == DatabaseAccessKind.Tenant && entry.State == EntityState.Modified
                    && entry.Entity is Entities.Identity.AuthenticationSession { CredentialRevision: not null } stamped
                    && stamped.TenantId == _tenantId
                    && entry.Property(nameof(Entities.Identity.AuthenticationSession.CredentialRevision)).OriginalValue is null
                    && entry.Properties.Where(x => x.IsModified).All(x =>
                        x.Metadata.Name is nameof(Entities.Identity.AuthenticationSession.CredentialRevision)
                            or nameof(Entities.Identity.AuthenticationSession.Revision));

                if (!serviceAccountInsert && !sessionRevocation && !sessionCredentialRevision
                    && _accessKind is not (DatabaseAccessKind.Identity or DatabaseAccessKind.System or DatabaseAccessKind.Migration))
                    throw new InvalidOperationException("Identity data requires a trusted identity operation.");
            }
            else if (_accessKind is not (DatabaseAccessKind.System or DatabaseAccessKind.Migration) && !OwnSearchHistoryPreference(entry))
                throw new InvalidOperationException("Installation data requires a trusted system operation.");

            foreach (var property in entry.Properties.Where(p => p.Metadata.IsPrimaryKey()))
                if (property.CurrentValue is Guid value && value == Guid.Empty)
                    throw new InvalidOperationException("Canonical identifiers cannot be empty.");
        }
    }

    /// <summary>A workspace operation inserts or updates the invoking actor's own search history preference, never another actor's.</summary>
    private bool OwnSearchHistoryPreference(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry) =>
        _accessKind == DatabaseAccessKind.Tenant && entry.State is EntityState.Added or EntityState.Modified
        && entry.Entity is SearchHistoryPreference preference && _actorId is not null && preference.ActorId == _actorId;

    /// <summary>
    /// The audit rule. A tenant-scope row matches a tenant-bound context's tenant. An Identity context writes its bound actor's rows only, and
    /// tenant rows only for a session of that tenant created or revoked in the same save (<c>session.*</c>, the session as subject) or with a
    /// client connection or consent of that tenant. A tenant-bound System context (setup) writes the installation's <c>identity.created</c>
    /// only with an external identity of the subject actor added in the same save. An unbound System context is trusted.
    /// </summary>
    private bool CanWriteAudit(AuditEvent row, AuditPairing audit, HashSet<Guid> oauthTenants)
    {
        if (row.TenantId == Guid.Empty || row.ActorId == Guid.Empty)
            return false;

        return _accessKind switch
        {
            DatabaseAccessKind.Migration => true,
            DatabaseAccessKind.System when _tenantId is null => true,
            DatabaseAccessKind.System => row.TenantId == _tenantId
                || (row.TenantId is null && row.Action == "identity.created" && row.SubjectKind == AuditObjectKind.Actor
                    && audit.IdentityAdded(row.SubjectKey)),
            DatabaseAccessKind.Tenant => row.TenantId is not null && row.TenantId == _tenantId,
            DatabaseAccessKind.Identity => (_actorId is null || _actorId == row.ActorId)
                && (row.TenantId is not { } tenant
                    || (row.Action.StartsWith("session.", StringComparison.Ordinal) && row.SubjectKind == AuditObjectKind.Session
                        && audit.SessionChanged(tenant, row.SubjectKey))
                    || oauthTenants.Contains(tenant)),
            _ => false
        };
    }

    /// <summary>The rows of one save an audit entry may be paired with.</summary>
    private sealed class AuditPairing
    {
        private readonly Dictionary<Guid, AuditEvent> _events = [];
        private readonly HashSet<(Guid, string)> _sessions = [];
        private readonly HashSet<string> _identities = [];

        public AuditPairing(Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker tracker)
        {
            foreach (var entry in tracker.Entries<AuditEvent>().Where(x => x.State == EntityState.Added))
                _events[entry.Entity.AuditEventId] = entry.Entity;

            // Sessions this save creates or revokes.
            foreach (var entry in tracker.Entries<Entities.Identity.AuthenticationSession>())
                if (entry.State == EntityState.Added
                    || (entry.State == EntityState.Modified && entry.Entity.RevokedAt is not null
                        && entry.Property(nameof(Entities.Identity.AuthenticationSession.RevokedAt)).OriginalValue is null))
                    _sessions.Add((entry.Entity.TenantId, entry.Entity.SessionId.ToString("D")));

            foreach (var entry in tracker.Entries<Entities.Identity.ExternalIdentity>().Where(x => x.State == EntityState.Added))
                _identities.Add(entry.Entity.ActorId.ToString("D"));
        }

        /// <summary>The event a reference belongs to, added in the same save with the reference's tenant and time.</summary>
        public AuditEvent EventOf(AuditEventReference reference) =>
            _events.TryGetValue(reference.AuditEventId, out var row) && row.TenantId == reference.TenantId
                && row.CreatedAt == reference.CreatedAt
                ? row
                : throw new InvalidOperationException("An audit reference is written only with its event.");

        public bool SessionChanged(Guid tenant, string session) => _sessions.Contains((tenant, session));

        public bool IdentityAdded(string actor) => _identities.Contains(actor);
    }
}
