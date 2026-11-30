using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;

namespace Corfedo.Tools.Dependencies;

/// <summary>A package as tools take it: ecosystem/name with the ecosystem's token, such as npm/lodash, or a name alone where that is allowed.</summary>
internal readonly record struct PackageArgument
{
    public required DependencyEcosystem? Ecosystem { get; init; }
    public required string Name { get; init; }

    private static readonly (string Token, DependencyEcosystem Ecosystem)[] Ecosystems =
        [.. Enum.GetValues<DependencyEcosystem>().Select(x => (PackageNames.Token(x), x))];

    // The first segment names an ecosystem when it is one's token; npm scopes and Go module paths start with other segments.
    public static PackageArgument Parse(string value)
    {
        var text = value.Trim();
        var slash = text.IndexOf('/');
        if (slash > 0 && Ecosystems.FirstOrDefault(x => text.AsSpan(0, slash).Equals(x.Token, StringComparison.OrdinalIgnoreCase)) is { Token: not null } found
            && slash < text.Length - 1)
            return new() { Ecosystem = found.Ecosystem, Name = text[(slash + 1)..] };
        return new() { Ecosystem = null, Name = text };
    }

    /// <summary>The ecosystem a value names alone, as ecosystem/ or ecosystem/*; null for a package name.</summary>
    public static DependencyEcosystem? EcosystemAlone(string value)
    {
        var text = value.Trim();
        var slash = text.IndexOf('/');
        if (slash <= 0 || text[(slash + 1)..] is not ("" or "*")) return null;

        return Ecosystems.FirstOrDefault(x => text.AsSpan(0, slash).Equals(x.Token, StringComparison.OrdinalIgnoreCase)) is { Token: not null } found
            ? found.Ecosystem : null;
    }

    /// <summary>A package with its ecosystem; a name alone fails with a message naming the ecosystems.</summary>
    public static PackageArgument Qualified(string value, string parameter) => Parse(value) is { Ecosystem: not null } package ? package
        : throw new OperationFailure(FailureCode.InvalidArgument,
            $"Write {parameter} as ecosystem/name, such as npm/lodash; the ecosystems are {string.Join(", ", Ecosystems.Select(x => x.Token))}.");

    public override string ToString() => Ecosystem is { } ecosystem ? $"{PackageNames.Token(ecosystem)}/{Name}" : Name;
}
