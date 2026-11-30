using System.Collections;

namespace Corfedo.Intelligence.Dependencies.Packages;

/// <summary>
/// The package directory's repository sets. A package's set holds the ordinals of the repositories whose included build uses
/// it: sorted ordinals (<c>Members</c>, <c>integer[]</c>) up to <see cref="SparseLimit"/> members, a bit string of the
/// tenant's <c>SetLength</c> bits (<c>MemberBits</c>, <c>bit varying</c>, bit n is the ordinal n) above it. A set is promoted
/// to bits when it grows past the limit and is not demoted when it shrinks; a rebuild chooses the form from the size.
/// </summary>
internal static class DirectorySets
{
    public const int SparseLimit = 64;

    // SetLength is a multiple of this and grows by it when an ordinal reaches it.
    public const int Growth = 1024;

    /// <summary>The smallest set length that holds the ordinals below <paramref name="nextOrdinal"/>.</summary>
    public static int LengthFor(int nextOrdinal) => Math.Max(Growth, (nextOrdinal + Growth - 1) / Growth * Growth);

    /// <summary>A bit string of <paramref name="length"/> bits with the ordinals set, as a <c>bit varying</c> parameter.</summary>
    public static BitArray Bits(IEnumerable<int> ordinals, int length)
    {
        var bits = new BitArray(length);
        foreach (var ordinal in ordinals) bits[ordinal] = true;
        return bits;
    }

    /// <summary>The ordinals of a set in either form, ascending.</summary>
    public static IEnumerable<int> Ordinals(int[]? members, BitArray? bits) =>
        members ?? (bits is null ? [] : Enumerable.Range(0, bits.Length).Where(i => bits[i]));

    /// <summary>
    /// Adds <c>@ordinal</c> to the sets of the packages <c>unnest(@ecosystems, @names)</c>, creating rows for packages without
    /// one; the ordinal is not yet a member. A sparse set past the limit becomes a bit string of <c>@length</c> bits.
    /// </summary>
    public static readonly string AddSql = $$"""
        INSERT INTO intelligence.dependency_workspace_packages AS w ("TenantId", "Ecosystem", "CanonicalName", "Name", "Members", "MemberBits",
            "Repositories", "Versions", "Newest", "Open", "Uncertain", "RankCounts", "MaxRank")
        SELECT @tenant, k.e, k.c, '', ARRAY[@ordinal], NULL, 1, 0, ARRAY[]::character varying[], 0, 0, ARRAY[0, 0, 0, 0, 0, 0], -1
        FROM unnest(@ecosystems, @names) AS k(e, c)
        ON CONFLICT ("TenantId", "Ecosystem", "CanonicalName") DO UPDATE SET
            "Members" = CASE WHEN w."MemberBits" IS NULL AND coalesce(cardinality(w."Members"), 0) < {{SparseLimit}}
                THEN (SELECT array_agg(m ORDER BY m) FROM unnest(array_append(w."Members", @ordinal)) m) END,
            "MemberBits" = CASE WHEN w."MemberBits" IS NOT NULL THEN set_bit(w."MemberBits", @ordinal, 1)
                WHEN cardinality(w."Members") >= {{SparseLimit}}
                THEN (SELECT bit_or(set_bit(repeat('0', @length)::varbit, m, 1)) FROM unnest(array_append(w."Members", @ordinal)) m) END,
            "Repositories" = w."Repositories" + 1
        """;

    /// <summary>Removes <c>@ordinal</c>, a member, from the sets of the packages <c>unnest(@ecosystems, @names)</c>; an emptied set is
    /// null.</summary>
    public const string RemoveSql = """
        UPDATE intelligence.dependency_workspace_packages w SET
            "Members" = NULLIF(array_remove(w."Members", @ordinal), ARRAY[]::integer[]),
            "MemberBits" = CASE WHEN w."Repositories" > 1 THEN set_bit(w."MemberBits", @ordinal, 0) END,
            "Repositories" = w."Repositories" - 1
        FROM unnest(@ecosystems, @names) AS k(e, c)
        WHERE w."TenantId" = @tenant AND w."Ecosystem" = k.e AND w."CanonicalName" = k.c
        """;

    /// <summary>Extends every bit string of the tenant by <see cref="Growth"/> zero bits.</summary>
    public static readonly string ExtendSql = $"""
        UPDATE intelligence.dependency_workspace_packages SET "MemberBits" = "MemberBits" || repeat('0', {Growth})::varbit
        WHERE "TenantId" = @tenant AND "MemberBits" IS NOT NULL
        """;
}
