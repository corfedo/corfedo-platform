namespace Corfedo.Data.Entities.Catalog;

// PostgreSQL advances this authority in the transaction that changes repository names or eligibility.
public sealed class TenantCatalogueState
{
    public Guid TenantId { get; set; }
    public long Revision { get; set; }
}
