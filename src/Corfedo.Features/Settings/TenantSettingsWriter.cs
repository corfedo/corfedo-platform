using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Settings;

/// <summary>
/// The only writer of tenant settings. A change locks the tenant's settings row, records an audit event and a TenantSettings
/// change row in the caller's transaction; the change feed then reloads the tenant's <see cref="TenantSettings"/> everywhere.
/// </summary>
public sealed class TenantSettingsWriter(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
{
    /// <summary>
    /// Applies <paramref name="change"/> to the current settings and audits it as <paramref name="action"/>. It returns the previous and new
    /// values for the audit detail, or null when the setting already has the value; nothing is written then.
    /// </summary>
    public async Task ChangeAsync(AuditAction<AuditChange<string>> action, Func<TenantSettingsState, (string From, string To)?> change,
        CancellationToken cancellationToken)
    {
        var tenant = invocation.TenantId;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO identity.tenant_settings (\"TenantId\") VALUES ({tenant}) ON CONFLICT (\"TenantId\") DO NOTHING", cancellationToken);
        var state = await db.TenantSettings.FromSqlInterpolated($"SELECT * FROM identity.tenant_settings WHERE \"TenantId\" = {tenant} FOR UPDATE")
            .SingleAsync(cancellationToken);
        if (change(state) is not { } changed) return;
        state.Revision = checked(state.Revision + 1);
        audit.Append(db, source, action.For(AuditRef.Tenant(tenant), new() { From = changed.From, To = changed.To }));
        ChangeFeed.Record(db, ChangeKind.TenantSettings, tenant, null, state.Revision);
        await db.SaveChangesAsync(cancellationToken);
    }
}
