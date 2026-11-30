namespace Corfedo.Data.Entities.System;

public sealed class Installation
{
    public int InstallationId { get; set; } = 1;
    /// <summary>The hosting mode, stored when setup creates the first workspace; null before.</summary>
    public bool? SingleTenant { get; set; }
    /// <summary>The setup workspace, stored with the hosting mode; the single workspace of a single-tenant installation.</summary>
    public Guid? DefaultTenantId { get; set; }
    public DateTimeOffset? SetupCompletedAt { get; set; }
    public long ConfigurationRevision { get; set; } = 1;
}

public sealed class DataProtectionKey
{
    public Guid KeyId { get; set; }
    public string FriendlyName { get; set; } = "";
    public string Xml { get; set; } = "";
}
