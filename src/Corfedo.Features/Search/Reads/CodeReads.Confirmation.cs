using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Search.Reads;

public sealed record ConfirmCodeRead
{
    public required PreparedCodeRead Snapshot { get; init; }
    // Search delivery can lose members; content and hydration remain strict. This never changes a frozen engine execution group's scope.
    public bool AllowScopeReduction { get; init; }
}

public sealed partial class CodeReads
{
    public async ValueTask<PreparedCodeRead> ConfirmAsync(ConfirmCodeRead request, CancellationToken ct = default)
    {
        var caller = invocation.Authority;
        var original = request.Snapshot;
        if (original?.RoutingAuthority is null || original.Authority.TenantId != caller.TenantId || original.Authority.ActorId != caller.ActorId
            || original.ContinuityId != caller.ContinuityId)
            throw new OperationFailure(FailureCode.PermissionDenied, "The read snapshot belongs to another invocation continuity.");
        if (original.Repositories.Count is < 1 or > RepositoryScopeResolution.MaximumRepositories)
            throw new OperationFailure(FailureCode.InvalidArgument, "The read snapshot requires 1–10000 repositories.");
        var ids = ReadScopeValidation.Repositories(original.Repositories.Select(x => x.RepositoryId).ToArray());
        var (current, permitted) = await reader.ReadPermittedAsync(ct);
        var allowed = Allowed(ids, permitted.RepositoryIds, request.AllowScopeReduction);
        var selection = original.Selection is null ? null : SearchScopeResolution.Confirm(original.Selection, permitted, allowed);
        var captured = routing.Capture(current.Caller.TenantId);
        var source = original.Repositories;
        var pins = source.ToDictionary(x => x.RepositoryId, x => x.BuildId);
        var projected = ReadRoutes.Project(allowed, pins, permitted.Names, captured, nodes.Current(current.Now), current.Now, original.AdmittedAt);
        var delivery = allowed.ToHashSet();
        var routes = Array.AsReadOnly(projected.Where(x => delivery.Contains(x.RepositoryId)).ToArray());
        var qualifications = ReadRoutes.Qualifications(routes, captured.Nodes);
        var key = captured.Key;
        // A read keeps the retained build it was admitted on after RetainUntil passes. An addressed read whose build was replaced
        // by a later publication since preparation is stale, not unavailable.
        var address = original.Address;
        if (address is { Stale: false } && routes is [{ BuildId: { } build } route]
            && captured.Repositories.GetValueOrDefault(route.RepositoryId) is var publication
            && CodeAddressing.Resolves(publication, build, original.AdmittedAt) is null)
            address = (address with { ServingRevision = publication?.Serving?.Commit }).AsStale();
        return original with { Address = address, Authority = original.Authority with { TenantAccessRevision = current.Caller.AccessRevision,
                ActorSecurityRevision = current.Caller.SecurityRevision },
            Repositories = routes, RoutingAuthority = key, RoutingRevision = key.RoutingRevision, NodeQualifications = qualifications,
            ScopeReduced = original.ScopeReduced || allowed.Length != ids.Length, Selection = selection,
            ExpiresAt = ReadRoutes.Expiry(original.ExpiresAt, routes) };
    }

    private static long[] Allowed(long[] original, IReadOnlyList<long> permitted, bool reduce)
    {
        if (!reduce)
        {
            ReadScopeValidation.RequireAllowed(permitted, original);
            return original;
        }
        var allowed = original.Where(id => ReadScopeValidation.Contains(permitted, id)).ToArray();
        if (allowed.Length == 0) throw new OperationFailure(FailureCode.PermissionDenied, "No repository in the original scope remains authorized.");
        return allowed;
    }
}
