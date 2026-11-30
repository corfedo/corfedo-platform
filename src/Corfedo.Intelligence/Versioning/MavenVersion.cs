using System.Globalization;
using System.Numerics;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// A Maven version ordered like Maven 3.9's <c>ComparableVersion</c>: dot- and dash-separated items, with a new sublist
/// at every dash, at every transition between digits and letters, and before a qualifier that follows other items, so
/// <c>1.0.RC1</c> equals <c>1.0-RC1</c>. Numbers compare numerically; qualifiers rank alpha &lt; beta &lt; milestone &lt;
/// rc &lt; snapshot &lt; release &lt; sp &lt; unknown qualifiers (ordinal); trailing null items (0, release qualifiers,
/// empty lists) are dropped.
/// </summary>
public sealed class MavenVersion : IComparable<MavenVersion>
{
    private readonly Items root;

    private MavenVersion(Items root) => this.root = root;

    public static MavenVersion? Parse(string text)
    {
        var version = text.Trim().ToLowerInvariant();
        if (version.Length == 0) return null;
        var root = new Items();
        var stack = new Stack<Items>([root]);
        var current = root;
        var digit = false;
        var start = 0;
        void Nest()
        {
            var child = new Items();
            current.Add(child);
            stack.Push(child);
            current = child;
        }
        for (var i = 0; i < version.Length; i++)
        {
            var c = version[i];
            if (c is '.' or '-')
            {
                current.Add(i == start ? Number.Zero : Item(digit, version[start..i], false));
                start = i + 1;
                if (c == '-') Nest();
            }
            else if (char.IsAsciiDigit(c))
            {
                if (!digit && i > start)
                {
                    // A qualifier opens a sublist like a dash does (1.0.0.X1 < 1.0.0-X2).
                    if (!current.IsNull) Nest();
                    current.Add(new Qualifier(version[start..i], followedByDigit: true));
                    start = i;
                    Nest();
                }

                digit = true;
            }
            else
            {
                if (digit && i > start)
                {
                    current.Add(Item(true, version[start..i], false));
                    start = i;
                    Nest();
                }

                digit = false;
            }
        }

        if (version.Length > start)
        {
            if (!digit && !current.IsNull) Nest();
            current.Add(Item(digit, version[start..], false));
        }
        while (stack.Count > 0) stack.Pop().Normalize();
        return new(root);
    }

    private static IItem Item(bool digit, string text, bool followedByDigit) =>
        digit ? new Number(BigInteger.Parse(text, CultureInfo.InvariantCulture)) : new Qualifier(text, followedByDigit);

    public int CompareTo(MavenVersion? other) => other is null ? 1 : Math.Sign(root.Compare(other.root));

    private interface IItem
    {
        bool IsNull { get; }
        int Compare(IItem? other);
    }

    private sealed class Number(BigInteger value) : IItem
    {
        public static readonly Number Zero = new(BigInteger.Zero);

        public bool IsNull => value.IsZero;

        public int Compare(IItem? other) => other switch
        {
            null => value.IsZero ? 0 : 1,
            Number n => value.CompareTo(n.Value),
            _ => 1
        };

        public BigInteger Value => value;
    }

    private sealed class Qualifier : IItem
    {
        private static readonly string[] Known = ["alpha", "beta", "milestone", "rc", "snapshot", "", "sp"];
        private static readonly string Release = Array.IndexOf(Known, "").ToString(CultureInfo.InvariantCulture);
        private readonly string value;

        public Qualifier(string text, bool followedByDigit)
        {
            if (followedByDigit && text.Length == 1) text = text switch { "a" => "alpha", "b" => "beta", "m" => "milestone", _ => text };
            value = text switch { "ga" or "final" or "release" => "", "cr" => "rc", _ => text };
        }

        // Known qualifiers by position; unknown ones after them, ordinally.
        private string Rank => Array.IndexOf(Known, value) is var i and >= 0 ? i.ToString(CultureInfo.InvariantCulture) : $"{Known.Length}-{value}";

        public bool IsNull => Rank == Release;

        public int Compare(IItem? other) => other switch
        {
            null => string.CompareOrdinal(Rank, Release),
            Qualifier q => string.CompareOrdinal(Rank, q.Rank),
            _ => -1
        };
    }

    private sealed class Items : IItem
    {
        private readonly List<IItem> items = [];

        public bool IsNull => items.Count == 0;

        public void Add(IItem item) => items.Add(item);

        public void Normalize()
        {
            for (var i = items.Count - 1; i >= 0; i--)
            {
                if (items[i].IsNull) items.RemoveAt(i);
                else if (items[i] is not Items) break;
            }
        }

        public int Compare(IItem? other)
        {
            switch (other)
            {
                case null:
                    foreach (var item in items)
                        if (item.Compare(null) is var c and not 0) return c;
                    return 0;
                case Number: return -1;
                case Qualifier: return 1;
            }
            var list = ((Items)other).items;
            for (var i = 0; i < Math.Max(items.Count, list.Count); i++)
            {
                var l = i < items.Count ? items[i] : null;
                var r = i < list.Count ? list[i] : null;
                var c = l is null ? r is null ? 0 : -r!.Compare(null) : l.Compare(r);
                if (c != 0) return c;
            }
            return 0;
        }
    }
}
