using System.Linq.Expressions;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Paging;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ClientConnections;

public sealed record RepositorySelectionChoice
{
    public required long RepositoryId { get; init; }
    public required string Name { get; init; }
}

public sealed record RepositorySelectionPage
{
    public required IReadOnlyList<RepositorySelectionChoice> Repositories { get; init; }
    public string? NextCursor { get; init; }
    /// <summary>On the first page of a listing limited to what the caller can see: the eligible repositories left out.</summary>
    public int? HiddenRepositoryCount { get; init; }
}

/// <summary>Connection selection is checked against product entitlements at creation and remains an upper bound at admission.</summary>
public static class ConnectionRepositorySelection
{
    private static IQueryable<RepositoryAccessSnapshot> Eligible(CorfedoDbContext db, Guid tenant, Guid actor, IEnumerable<string> scopes)
    {
        // A repository is eligible when the person holds every permission of at least one requested repository scope;
        // the scopes stay a ceiling and admission intersects them with current roles per repository.
        var row = Expression.Parameter(typeof(RepositoryAccessSnapshot));
        var held = Expression.Convert(Expression.Property(row, nameof(RepositoryAccessSnapshot.Permissions)), typeof(long));
        var any = scopes.Distinct(StringComparer.Ordinal).Select(x => (long)OAuthPermissionMapping.Map([x]).Repository).Where(x => x != 0).Distinct()
            .Select(mask => (Expression)Expression.Equal(Expression.And(held, Expression.Constant(mask)), Expression.Constant(mask)))
            .DefaultIfEmpty(Expression.Constant(false)).Aggregate(Expression.OrElse);
        // Identity scopes have no ambient tenant; the shared projection predicates every join on these identities.
        return ProductAccessQueries.Repositories(db, tenant, actor)
            .Where(Expression.Lambda<Func<RepositoryAccessSnapshot, bool>>(any, row));
    }

    public const int PageSize = 100;
    public const int MaximumQueryLength = 200;
    private const string Listing = "repository-selection";

    /// <summary>
    /// A page of the eligible repositories whose name contains <paramref name="query"/>, by lowercased name, then ID. With
    /// <paramref name="visible"/>, only those among them; the first page counts the eligible repositories it leaves out.
    /// </summary>
    public static async Task<RepositorySelectionPage> ListAsync(CorfedoDbContext db, Guid tenant, Guid actor, IEnumerable<string> scopes,
        string? query, string? cursor, IQueryable<RepositoryAccessSnapshot>? visible, CancellationToken ct)
    {
        var text = query?.Trim() ?? "";
        if (text.Length > MaximumQueryLength)
            throw new OperationFailure(FailureCode.InvalidArgument, $"The repository search must be at most {MaximumQueryLength} characters.");
        string[] requested = [.. scopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        // The cursor binds the actor, the search and the requested scopes: another selection lists other repositories.
        var scope = string.Join('\n', [actor.ToString("D"), text, .. requested]);
        var after = KeysetPosition<long>.ReadKeyed(cursor, Listing, scope);
        var eligible = Eligible(db, tenant, actor, requested);
        var shown = visible is null ? eligible : eligible.Where(x => visible.Select(v => v.RepositoryId).Contains(x.RepositoryId));
        var listed = shown.Select(x => new { x.RepositoryId, x.Name, Key = EF.Functions.Collate(x.Name.ToLower(), "C") });
        if (text.Length > 0) listed = listed.Where(x => EF.Functions.Like(x.Key, LikePattern.Containing(text.ToLowerInvariant())));
        if (after is not null) listed = listed.Where(x => string.Compare(x.Key, after.Key) > 0 || x.Key == after.Key && x.RepositoryId > after.Id);
        var rows = await listed.OrderBy(x => x.Key).ThenBy(x => x.RepositoryId).Take(PageSize + 1).ToArrayAsync(ct);
        var page = rows.Take(PageSize).ToArray();
        int? hidden = visible is not null && cursor is null ? await eligible.CountAsync(ct) - await shown.CountAsync(ct) : null;
        return new()
        {
            Repositories = [.. page.Select(x => new RepositorySelectionChoice { RepositoryId = x.RepositoryId, Name = x.Name })],
            NextCursor = rows.Length > PageSize ? new KeysetPosition<long> { Key = page[^1].Key, Id = page[^1].RepositoryId }.Write(Listing, scope) : null,
            HiddenRepositoryCount = hidden
        };
    }

    /// <summary>
    /// The repositories of <paramref name="ids"/> that are eligible for the scopes, and with <paramref name="visible"/> among those.
    /// </summary>
    public static async Task<IReadOnlySet<long>> AvailableAsync(CorfedoDbContext db, Guid tenant, Guid actor, IEnumerable<string> scopes,
        IReadOnlyCollection<long> ids, IQueryable<RepositoryAccessSnapshot>? visible, CancellationToken ct)
    {
        var eligible = Eligible(db, tenant, actor, scopes).Where(x => ids.Contains(x.RepositoryId));
        if (visible is not null) eligible = eligible.Where(x => visible.Select(v => v.RepositoryId).Contains(x.RepositoryId));
        return (await eligible.Select(x => x.RepositoryId).ToArrayAsync(ct)).ToHashSet();
    }

    public static async Task RequireAsync(CorfedoDbContext db, Guid tenant, Guid actor, IEnumerable<string> scopes,
        ResourceKindSelection selection, CancellationToken ct)
    {
        selection.Validate();
        if (selection.Mode == ResourceSelectionMode.All) return;
        var ids = selection.Ids.ToArray();
        if (await Eligible(db, tenant, actor, scopes).CountAsync(x => ids.Contains(x.RepositoryId), ct) != ids.Length)
            throw new OperationFailure(FailureCode.PermissionDenied, "The repository selection is not available for these permissions.");
    }

    public static void Store(CorfedoDbContext db, ClientConnection connection, ResourceKindSelection selection)
    {
        connection.RepositorySelection = (RepositorySelectionMode)selection.Mode;
        db.ClientConnectionRepositories.AddRange(selection.Ids.Select(id => new ClientConnectionRepository
        { TenantId = connection.TenantId, ClientConnectionId = connection.ClientConnectionId, RepositoryId = id }));
    }

    public static async Task<ResourceSelection> ReadAsync(CorfedoDbContext db, ClientConnection connection, CancellationToken ct)
    {
        if (!Enum.IsDefined(connection.RepositorySelection))
            throw new OperationFailure(FailureCode.Unauthenticated, "Invalid connection repository selection.");
        var ids = connection.RepositorySelection == RepositorySelectionMode.Only
            ? await db.InScope(db.ClientConnectionRepositories).AsNoTracking()
                .Where(x => x.TenantId == connection.TenantId && x.ClientConnectionId == connection.ClientConnectionId)
                .OrderBy(x => x.RepositoryId).Select(x => x.RepositoryId).Take(ResourceKindSelection.MaximumResources + 1).ToArrayAsync(ct)
            : [];
        return new() { Repositories = new() { Mode = (ResourceSelectionMode)connection.RepositorySelection, Ids = ids } };
    }
}
