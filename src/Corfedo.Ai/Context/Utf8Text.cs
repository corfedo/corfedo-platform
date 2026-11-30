using System.Text;

namespace Corfedo.Ai.Context;

internal static class Utf8Text
{
    /// <summary>
    /// The longest prefix of <paramref name="text"/> that ends on a whole character and takes at most <paramref name="bytes"/> UTF-8 bytes,
    /// measured as XML element text (<c>&amp;</c>, <c>&lt;</c> and <c>&gt;</c> escaped) when <paramref name="escaped"/>.
    /// </summary>
    public static string Prefix(string text, int bytes, bool escaped = false)
    {
        var length = 0;
        for (var used = 0; length < text.Length;)
        {
            var width = char.IsHighSurrogate(text[length]) && length + 1 < text.Length ? 2 : 1;
            var size = Size(text.AsSpan(length, width), escaped);
            if (used + size > bytes) break;
            used += size;
            length += width;
        }
        return length == text.Length ? text : text[..length];
    }

    /// <summary>The longest suffix of <paramref name="text"/> that starts on a whole character and takes at most <paramref name="bytes"/> UTF-8 bytes.</summary>
    public static string Suffix(string text, int bytes)
    {
        var start = text.Length;
        for (var used = 0; start > 0;)
        {
            var width = char.IsLowSurrogate(text[start - 1]) && start > 1 ? 2 : 1;
            var size = Size(text.AsSpan(start - width, width));
            if (used + size > bytes) break;
            used += size;
            start -= width;
        }
        return start == 0 ? text : text[start..];
    }

    /// <summary>The UTF-8 size of <paramref name="text"/>, as XML element text when <paramref name="escaped"/>.</summary>
    public static int Size(ReadOnlySpan<char> text, bool escaped = false)
    {
        var size = Encoding.UTF8.GetByteCount(text);
        if (!escaped) return size;
        foreach (var c in text)
            size += c switch { '&' => 4, '<' or '>' => 3, _ => 0 };
        return size;
    }
}
