using Corfedo.Contracts.Authorization;
using Corfedo.Data.Entities.Identity;

namespace Corfedo.Features.Search.Diagnostics;

/// <summary>Who may receive search diagnostics under the tenant's SearchDiagnostics setting.</summary>
public static class SearchDiagnosticsAccess
{
    public static bool Allows(SearchDiagnosticsVisibility setting, TenantPermissions permissions) => setting switch
    {
        SearchDiagnosticsVisibility.Everyone => true,
        SearchDiagnosticsVisibility.Administrators => (permissions & TenantPermissions.SearchDiagnosticsRead) != 0,
        _ => false
    };
}
