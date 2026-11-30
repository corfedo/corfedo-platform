namespace Corfedo.Data.Entities.Identity;

/// <summary>Tenant-wide settings. A tenant without a row has the defaults; the first change creates it.</summary>
public sealed class TenantSettingsState
{
    public Guid TenantId { get; set; }
    // Advances with every change; the TenantSettings change row carries it.
    public long Revision { get; set; }
    public SearchDiagnosticsVisibility SearchDiagnostics { get; set; } = SearchDiagnosticsVisibility.Administrators;
    // Whether holders of AuditRead see the network addresses of audit entries.
    public bool ShowNetworkAddresses { get; set; }
    // Whether builds mask catalogued credentials before indexing; the installation can force it on.
    public bool MaskCredentials { get; set; } = true;
}

// Who may request search diagnostics: nobody, holders of SearchDiagnosticsRead, or every member.
public enum SearchDiagnosticsVisibility { None = 0, Administrators = 1, Everyone = 2 }
