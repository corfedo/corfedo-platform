using Corfedo.Contracts.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Search.Diagnostics;
using Corfedo.Features.Settings;

namespace Corfedo.Features.Search.State;

/// <summary>Current in-memory product, permission and routing authority for protected reads.</summary>
public sealed class ReadAuthority(SnapshotStore<Guid, TenantAuthorization> authorizations, SnapshotStore<Guid, TenantSettings> settings,
    RoutingStore routing, NodeStore nodes, ChangeFeedClock clock,
    Corfedo.Runtime.Execution.InvocationContext invocation, Corfedo.Runtime.Execution.OperationAccess operation)
{
    /// <summary>
    /// The caller's access episode at the operation's first admission; null before it. Later admissions of the same operation, such as a
    /// read's confirmation, keep it, so work the operation completes later is bound to the episode that admitted it.
    /// </summary>
    internal AccessStamp? Admitted { get; private set; }

    internal async Task<(ReadAuthorityView Authority, RepositoryEntitlements Permissions)> ReadPermittedAsync(
        CancellationToken ct, RepositoryPermissions required = RepositoryPermissions.CodeRead)
    {
        var caller = invocation.Authority;
        caller.Validate();
        // The source always returns a value; the store checks feed freshness for it, and routing and node reads check it here.
        var authorization = (await authorizations.GetAsync(caller.TenantId, ct))!;
        clock.RequireFresh();
        var (product, permitted) = authorization.Evaluate(caller, required);
        Admitted ??= product.Stamp();
        operation.RecordRepositories(required);
        var routes = routing.Capture(product.TenantId);
        var now = clock.DatabaseNow;
        return (new() { Caller = product, Now = now, CatalogueRevision = routes.Key.CatalogueRevision,
            RoutingRevision = routes.Key.RoutingRevision, PolicyRevision = routes.Key.PolicyRevision, RetentionSeconds = routes.RetentionSeconds,
            Nodes = nodes.Current(now).Values.ToArray() }, permitted);
    }

    // Whether the caller may receive search diagnostics; reads the cached tenant settings and authorization, not the database.
    internal async Task<bool> DiagnosticsAllowedAsync(CancellationToken ct)
    {
        var caller = invocation.Authority;
        var setting = (await settings.GetAsync(caller.TenantId, ct))!.SearchDiagnostics;
        if (setting == SearchDiagnosticsVisibility.None) return false;
        var authorization = (await authorizations.GetAsync(caller.TenantId, ct))!;
        return SearchDiagnosticsAccess.Allows(setting, authorization.DelegatedTenantPermissions(caller));
    }

    // Up to count permitted repositories after the given ID with their permissions, and the tenant's routing for their serving builds.
    internal async Task<(IReadOnlyList<PermittedRepository> Repositories, RoutingView Routes)> ListPermittedAsync(
        RepositoryPermissions required, long? afterRepositoryId, int count, CancellationToken ct)
    {
        var caller = invocation.Authority;
        caller.Validate();
        // The source always returns a value; the store checks feed freshness for it, and routing and node reads check it here.
        var authorization = (await authorizations.GetAsync(caller.TenantId, ct))!;
        clock.RequireFresh();
        var (product, repositories) = authorization.List(caller, required, afterRepositoryId);
        Admitted ??= product.Stamp();
        operation.RecordRepositories(required);
        // A listing shows the repositories present on their forge; one gone from it is still addressed by its ID.
        return (repositories.Where(x => !x.Repository.Gone).Take(count).ToArray(), routing.Capture(product.TenantId));
    }
}
