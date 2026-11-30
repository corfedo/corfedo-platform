using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Setup;

/// <summary>
/// The workspace an operator command names by its address (<see cref="Slug"/>), or the installation's only workspace when it names none, looked
/// up across workspaces before the command's change in that workspace (<c>recovery issue</c>, <c>network-policy</c>).
/// </summary>
[Operation("access.setup.resolve_operator_workspace", PlatformRole.Operator)]
public sealed record ResolveOperatorWorkspace : IInstallationOperation<OperatorWorkspace>
{
    public string? Slug { get; init; }
}

public sealed record OperatorWorkspace
{
    public required Guid TenantId { get; init; }
    public required string Slug { get; init; }
}

public sealed class ResolveOperatorWorkspaceHandler(CorfedoDbContext db) : IOperationHandler<ResolveOperatorWorkspace, OperatorWorkspace>
{
    public async ValueTask<OperatorWorkspace> Handle(ResolveOperatorWorkspace request, CancellationToken cancellationToken)
    {
        if (request.Slug is not null)
        {
            var slug = request.Slug.ToLowerInvariant();
            return await db.AcrossTenants(db.Tenants).Where(x => x.Slug == slug)
                    .Select(x => new OperatorWorkspace { TenantId = x.TenantId, Slug = x.Slug }).SingleOrDefaultAsync(cancellationToken)
                ?? throw new OperationFailure(FailureCode.NotFound, "No workspace has this address.");
        }
        var workspaces = await db.AcrossTenants(db.Tenants).OrderBy(x => x.Slug).Take(2)
            .Select(x => new OperatorWorkspace { TenantId = x.TenantId, Slug = x.Slug }).ToArrayAsync(cancellationToken);
        return workspaces switch
        {
            [var only] => only,
            [] => throw new OperationFailure(FailureCode.NotFound, "This installation has no workspace yet. Finish setup with the setup secret."),
            _ => throw new OperationFailure(FailureCode.InvalidArgument, "This installation has more than one workspace. Name one with --workspace and its address.")
        };
    }
}
