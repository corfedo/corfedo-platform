using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Paging;

/// <summary>
/// Opaque page cursors: newline-separated fields in URL-safe Base64. The first field names the listing; the last field may contain
/// newlines.
/// </summary>
public static class PageCursor
{
    public static string Encode(params string[] fields) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Join('\n', fields)));

    public static string[] Decode(string cursor, string listing, int count)
    {
        try
        {
            var fields = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor)).Split('\n', count);
            if (fields.Length == count && fields[0] == listing) return fields;
        }
        catch (FormatException) { }
        throw Invalid();
    }

    public static long Id(string field) =>
        long.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : throw Invalid();

    public static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static OperationFailure Invalid() => new(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
}
