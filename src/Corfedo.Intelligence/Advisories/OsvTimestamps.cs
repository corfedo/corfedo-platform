namespace Corfedo.Intelligence.Advisories;

/// <summary>
/// OSV modification keys. A timestamp is strict RFC 3339 in UTC (<c>YYYY-MM-DDTHH:MM:SS[.f]Z</c>, 0–9 fractional digits)
/// and becomes nanoseconds since the Unix epoch. Listings and records render one instant with different digit counts, so
/// keys, never strings, are compared; DateTimeOffset and timestamptz keep only 100 ns and 1 µs and are display copies.
/// </summary>
public static class OsvTimestamps
{
    private const long NanosPerSecond = 1_000_000_000;

    public static bool TryParse(ReadOnlySpan<char> text, out long nanos)
    {
        nanos = 0;
        if (text.Length < 20 || text[^1] != 'Z' || text[4] != '-' || text[7] != '-' || text[10] != 'T' || text[13] != ':' || text[16] != ':'
            || !Digits(text[..4], out var year) || !Digits(text[5..7], out var month) || !Digits(text[8..10], out var day)
            || !Digits(text[11..13], out var hour) || !Digits(text[14..16], out var minute) || !Digits(text[17..19], out var second)
            || month is < 1 or > 12 || day < 1 || year < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59)
            return false;
        long fraction = 0;
        var rest = text[19..^1];
        if (rest.Length > 0)
        {
            if (rest[0] != '.' || rest.Length is < 2 or > 10 || !Digits(rest[1..], out var digits)) return false;
            fraction = digits;
            for (var i = rest.Length - 1; i < 9; i++) fraction *= 10;
        }
        var seconds = (new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond;
        if (seconds > (long.MaxValue - fraction) / NanosPerSecond || seconds < long.MinValue / NanosPerSecond + 1) return false;
        nanos = seconds * NanosPerSecond + fraction;
        return true;
    }

    /// <summary>The display copy, truncated to the microsecond that PostgreSQL stores.</summary>
    public static DateTimeOffset ToDateTimeOffset(long nanos) =>
        new(DateTime.UnixEpoch.AddTicks(Math.DivRem(nanos, 1000, out var remainder) * 10 - (remainder < 0 ? 10 : 0)), TimeSpan.Zero);

    private static bool Digits(ReadOnlySpan<char> text, out int value)
    {
        value = 0;
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c)) return false;
            value = value * 10 + (c - '0');
        }
        return true;
    }
}
