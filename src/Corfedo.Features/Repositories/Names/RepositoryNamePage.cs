using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Repositories.Names;

/// <summary>
/// Pages of repositories from the authorization snapshot in canonical name order: the bounded sorted buffer entries, their order,
/// and the per-entry facts shared with the repository directory.
/// </summary>
internal static class RepositoryNamePage
{
    // A cursor position has no repository.
    public sealed record Entry
    {
        public required string Name { get; init; }
        public required long RepositoryId { get; init; }
        public AuthorizedRepositoryName? Repository { get; init; }
    }

    // Canonical name case-insensitively, then ordinally, then ID.
    public static readonly IComparer<Entry> Order = Comparer<Entry>.Create((a, b) =>
    {
        var order = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        if (order == 0) order = StringComparer.Ordinal.Compare(a.Name, b.Name);
        return order != 0 ? order : a.RepositoryId.CompareTo(b.RepositoryId);
    });

    /// <summary>Inserts the entry in order, keeping at most <paramref name="capacity"/> entries.</summary>
    public static void Insert(List<Entry> page, Entry entry, int capacity)
    {
        if (page.Count == capacity && Order.Compare(entry, page[^1]) >= 0) return;
        var position = page.BinarySearch(entry, Order);
        page.Insert(position < 0 ? ~position : position, entry);
        if (page.Count > capacity) page.RemoveAt(page.Count - 1);
    }

    public static string ForgeHost(string forgeOrigin) =>
        Uri.TryCreate(forgeOrigin, UriKind.Absolute, out var origin) && origin.Host.Length > 0 ? origin.IdnHost
            : throw new OperationFailure(FailureCode.Unavailable, "Repository name metadata is unavailable.");

    // Whether the repository is among the IDs a permission read returned; they are ascending.
    public static bool Permitted(IReadOnlyList<long> permitted, long repositoryId)
    {
        var (low, high) = (0, permitted.Count - 1);
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            if (permitted[middle] == repositoryId) return true;
            if (permitted[middle] < repositoryId) low = middle + 1;
            else high = middle - 1;
        }
        return false;
    }
}
