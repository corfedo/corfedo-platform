using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Paging;

/// <summary>
/// A page position in a listing ordered by a sort key, then an ID. The key is null in a listing's tail of entries without one (unnamed
/// members, for example), which follows the keyed entries in ID order.
/// </summary>
public sealed record KeysetPosition<TId> where TId : ISpanParsable<TId>, IFormattable
{
    public required string? Key { get; init; }
    public required TId Id { get; init; }

    /// <summary>
    /// Reads a cursor written by <see cref="Write"/> for the same listing and scope. The scope is whatever selects the entries besides the
    /// position (the query, a filter, the listed subject), so a cursor never continues another listing.
    /// </summary>
    public static KeysetPosition<TId>? Read(string? cursor, string listing, string scope)
    {
        if (cursor is null) return null;
        // Fields: listing, scope, ID, whether the entry has a key, then the key, which may contain newlines.
        var fields = PageCursor.Decode(cursor, listing, 5);
        if (fields[1] != Scope(scope) || fields[3] is not ("0" or "1") || !TId.TryParse(fields[2], CultureInfo.InvariantCulture, out var id)
            || Text(id) != fields[2] || (fields[3] == "0" && fields[4].Length != 0))
            throw Invalid();
        return new() { Key = fields[3] == "1" ? fields[4] : null, Id = id };
    }

    /// <summary>Reads the position of a listing whose entries all have a key.</summary>
    public static KeysetPosition<TId>? ReadKeyed(string? cursor, string listing, string scope)
    {
        var position = Read(cursor, listing, scope);
        return position is { Key: null } ? throw Invalid() : position;
    }

    /// <summary>Reads the position of a listing ordered by ID alone.</summary>
    public static KeysetPosition<TId>? ReadUnkeyed(string? cursor, string listing, string scope)
    {
        var position = Read(cursor, listing, scope);
        return position is { Key: not null } ? throw Invalid() : position;
    }

    /// <summary>The cursor of a listing ordered by ID alone, after <paramref name="id"/>.</summary>
    public static string WriteUnkeyed(TId id, string listing, string scope) => new KeysetPosition<TId> { Key = null, Id = id }.Write(listing, scope);

    /// <summary>The cursor of the page after the entry at this position.</summary>
    public string Write(string listing, string scope) => PageCursor.Encode(listing, Scope(scope), Text(Id), Key is null ? "0" : "1", Key ?? "");

    private static OperationFailure Invalid() => new(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");

    private static string Text(TId id) => id.ToString(null, CultureInfo.InvariantCulture);

    // The scope is encoded, so a scope with newlines cannot shift the fields after it.
    private static string Scope(string scope) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(scope));
}

/// <summary>Name search shared by listings that match with <c>LIKE</c>.</summary>
public static class LikePattern
{
    /// <summary>A pattern matching values that contain <paramref name="text"/>, with its wildcards and the escape character escaped.</summary>
    public static string Containing(string text) =>
        "%" + text.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%";
}
