using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;

namespace Corfedo.Runtime.Execution;

/// <summary>
/// The declared entitlement requirement of the current actor operation or step, the snapshot its check produced and whether it ran.
/// Every entitlement API records here; the invoker rejects successful completion of an operation whose declared check did not run.
/// </summary>
public sealed class OperationAccess
{
    private TenantAccessSnapshot? _tenant;
    private RepositoryAccessSnapshot? _repository;
    public OperationDescriptor? Descriptor { get; private set; }
    public long RepositoryTarget { get; private set; }
    public bool Checked { get; private set; }
    public TenantAccessSnapshot Tenant => _tenant ?? throw new InvalidOperationException("The declared tenant check has not run.");
    public RepositoryAccessSnapshot Repository => _repository ?? throw new InvalidOperationException("The declared repository check has not run.");

    internal void Bind(OperationDescriptor descriptor, long repositoryTarget)
    {
        if (Descriptor is not null)
            throw new InvalidOperationException("Operation access cannot be rebound.");
        Descriptor = descriptor;
        RepositoryTarget = repositoryTarget;
    }

    public void RecordTenant(TenantPermissions required, TenantAccessSnapshot snapshot)
    {
        if (Descriptor is { Resource: OperationResource.Tenant } declared && Covers(required, declared.RequiredPermissions.Tenant))
        {
            _tenant = snapshot;
            Checked = true;
        }
    }

    public void RecordRepository(long repositoryId, RepositoryPermissions required, RepositoryAccessSnapshot snapshot)
    {
        if (Descriptor is { Resource: OperationResource.Repository } declared && repositoryId == RepositoryTarget
            && Covers(required, declared.RequiredPermissions.Repository))
        {
            _repository = snapshot;
            Checked = true;
        }
    }

    public void RecordRepositories(RepositoryPermissions required)
    {
        if (Descriptor is { Resource: OperationResource.Repositories } declared && Covers(required, declared.RequiredPermissions.Repository))
            Checked = true;
    }

    public void RecordActor()
    {
        if (Descriptor is { Resource: OperationResource.Actor }) Checked = true;
    }

    // An orchestrating operation is checked by its internal steps, each of which passes its own guard.
    internal void RecordStep()
    {
        if (Descriptor is { Check: EntitlementCheck.Steps }) Checked = true;
    }

    private static bool Covers(TenantPermissions required, TenantPermissions declared) => (required & declared) == declared;
    private static bool Covers(RepositoryPermissions required, RepositoryPermissions declared) => (required & declared) == declared;
}
