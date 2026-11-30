using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration;

public enum PersistenceClassification { TenantOwned, InstallationIdentity, InstallationOperational, PublicReference, HistoricalAudit, FrameworkOwned }

public static class PersistencePolicy
{
    public const string Classification = "Corfedo:Classification";
    public const string AppendOnly = "Corfedo:AppendOnly";
    public const string Immutable = "Corfedo:Immutable";
    // Tenant-owned rows that the trusted identity scope may also create, with an explicit tenant (authorization completion).
    public const string IdentityWritable = "Corfedo:IdentityWritable";
    // Tenant-owned tables whose rows without a tenant belong to the deployment; only system scopes write those rows.
    public const string DeploymentRows = "Corfedo:DeploymentRows";
    public static PersistenceClassification ClassificationOf(this IReadOnlyEntityType type) =>
        type.FindAnnotation(Classification)?.Value is PersistenceClassification value ? value
        : throw new InvalidOperationException($"Unclassified entity: {type.Name}");
    public static void Classify<TEntity>(this EntityTypeBuilder<TEntity> builder, PersistenceClassification classification, bool appendOnly = false)
        where TEntity : class
    {
        builder.HasAnnotation(Classification, classification);
        builder.HasAnnotation(AppendOnly, appendOnly);
    }
}
