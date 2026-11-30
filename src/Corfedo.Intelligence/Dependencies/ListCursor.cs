using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Paging;

namespace Corfedo.Intelligence.Dependencies;

/// <summary>The lists paged by <see cref="ListCursor"/>; a cursor continues only the list it names.</summary>
internal enum DependencyListing
{
    RepositoryDependencies,
    PackageRepositories,
    DependencyProjects,
    DependencyTree,
    PackageUses
}

/// <summary>
/// Page cursors of a list read whole and ordered in memory: the listing, a pin and the position of the next row, written with
/// <see cref="PageCursor"/>. The pin is a digest of the ordered rows' keys. A cursor continues only the list it was taken from; when
/// the rows changed, such as with a new serving build or a resolved finding, it fails with Conflict instead of skipping or repeating
/// rows.
/// </summary>
internal static class ListCursor
{
    // 48 bits: a changed list keeps its pin with a negligible probability.
    private const int PinBytes = 6;

    public static string Pin(IEnumerable<string> keys)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var key in keys)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(key));
            hash.AppendData("\n"u8);
        }
        return Base64Url.EncodeToString(hash.GetHashAndReset().AsSpan(0, PinBytes));
    }

    /// <summary>The position a cursor continues at, 0 without one.</summary>
    public static int Position(string? cursor, DependencyListing listing, string pin, int count)
    {
        if (cursor is null) return 0;
        var fields = PageCursor.Decode(cursor, listing.ToString(), 3);
        if (!int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var position) || position > count)
            throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
        if (fields[1] != pin)
            throw new OperationFailure(FailureCode.Conflict,
                "The list changed since this cursor was returned. Restart from the first page.");
        return position;
    }

    /// <summary>The cursor of the page after one ending before <paramref name="next"/>, or null at the end of the list.</summary>
    public static string? Next(DependencyListing listing, string pin, int next, int count) =>
        next < count ? PageCursor.Encode(listing.ToString(), pin, next.ToString(CultureInfo.InvariantCulture)) : null;
}
