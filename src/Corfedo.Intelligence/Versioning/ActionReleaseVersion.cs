using System.Globalization;
using System.Numerics;

namespace Corfedo.Intelligence.Versioning;

public enum ActionTagForm { Release, Moving, Other }

/// <summary>
/// A GitHub Actions release number as advisories publish it: dot-separated non-negative integers, missing components
/// counting as 0 (<c>41</c> is <c>41.0.0</c>), and an optional SemVer prerelease. No leading <c>v</c>; tags lose one
/// before they are compared (<see cref="FromTag"/>).
/// </summary>
public sealed class ActionReleaseVersion : IComparable<ActionReleaseVersion>
{
    private ActionReleaseVersion(BigInteger[] components, string[] prerelease)
    {
        Components = components;
        Prerelease = prerelease;
    }

    public IReadOnlyList<BigInteger> Components { get; }
    public IReadOnlyList<string> Prerelease { get; }

    public static ActionReleaseVersion? Parse(string text)
    {
        var dash = text.IndexOf('-');
        string[] prerelease = [];
        if (dash >= 0 && !StrictSemVer.Identifiers(text[(dash + 1)..], numericRule: true, out prerelease)) return null;
        var parts = (dash >= 0 ? text[..dash] : text).Split('.');
        return parts.All(x => x.Length > 0 && x.All(char.IsAsciiDigit))
            ? new([.. parts.Select(x => BigInteger.Parse(x, CultureInfo.InvariantCulture))], prerelease)
            : null;
    }

    /// <summary>A workflow ref without its one leading <c>v</c>; the text advisories list release versions in.</summary>
    public static string FromTag(string reference) => reference.StartsWith('v') ? reference[1..] : reference;

    /// <summary>
    /// The form of a workflow ref: a full release tag (<c>vX.Y.Z</c>, optionally with a prerelease), a moving major or
    /// minor tag (<c>vX</c>, <c>vX.Y</c>), or anything else (branches, abbreviated commits, non-numeric tags).
    /// </summary>
    public static ActionTagForm Classify(string reference) => Parse(FromTag(reference)) switch
    {
        { Components.Count: 3 } => ActionTagForm.Release,
        { Components.Count: 1 or 2, Prerelease.Count: 0 } => ActionTagForm.Moving,
        _ => ActionTagForm.Other
    };

    public int CompareTo(ActionReleaseVersion? other)
    {
        if (other is null) return 1;
        for (var i = 0; i < Math.Max(Components.Count, other.Components.Count); i++)
        {
            var c = (i < Components.Count ? Components[i] : 0).CompareTo(i < other.Components.Count ? other.Components[i] : 0);
            if (c != 0) return c;
        }
        return StrictSemVer.ComparePrerelease(Prerelease, other.Prerelease);
    }
}
