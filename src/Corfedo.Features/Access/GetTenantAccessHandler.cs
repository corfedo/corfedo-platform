using Corfedo.Runtime.Execution;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Repositories;
using Corfedo.Features.Search.Diagnostics;
using Corfedo.Features.Settings;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access;

// Reads the stored settings so the settings page sees its own change at once; search reads the cached TenantSettings snapshot.
public sealed class GetTenantAccessHandler(OperationAccess access, IApplicationAccess repositories, CorfedoDbContext db, RepositoryOptions options,
    AuditRetentionOptions audit)
    : IOperationHandler<GetTenantAccessRequest, GetTenantAccessResponse>
{
    public async ValueTask<GetTenantAccessResponse> Handle(GetTenantAccessRequest request, CancellationToken cancellationToken)
    {
        var tenant = access.Tenant;
        var settings = await TenantSettingsSource.ReadAsync(db, tenant.TenantId, cancellationToken);
        var setting = settings.SearchDiagnostics;
        var settingsWrite = (tenant.Permissions & TenantPermissions.SettingsWrite) != 0;
        return new()
        {
            Access = tenant, SearchDiagnosticsAllowed = SearchDiagnosticsAccess.Allows(setting, tenant.Permissions),
            SearchDiagnostics = settingsWrite ? (TenantSearchDiagnostics)setting : null,
            ShowNetworkAddresses = settingsWrite ? settings.ShowNetworkAddresses : null,
            CredentialMasking = settingsWrite ? new() { Enabled = BuildInputs.Workspace(settings.MaskCredentials, options).MaskCredentials,
                Forced = options.CredentialMasking == CredentialMaskingCeiling.Always } : null,
            AuditRetention = settingsWrite ? new() { Retention = audit.Retention } : null,
            BaseRepositoryRole = (AccessBaseRepositoryRole)await db.Tenants.AsNoTracking().Select(x => x.BaseRepositoryRole).SingleAsync(cancellationToken),
            // Repositories share few distinct permission sets, so their union is taken over the distinct sets.
            RepositoryPermissions = (await repositories.Repositories(RepositoryPermissions.None).Select(x => x.Permissions).Distinct().ToListAsync(cancellationToken))
                .Aggregate(RepositoryPermissions.None, (held, permissions) => held | permissions)
        };
    }
}
