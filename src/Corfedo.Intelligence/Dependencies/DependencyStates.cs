using Corfedo.Contracts.Dependencies;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies;

/// <summary>
/// The dependency state of a repository's serving build, defined once in SQL for every read that states it and for the
/// package directory's target: not indexed (no serving build), disabled (the build's captured settings disable
/// dependencies), pending (no dependency version yet), failed, or applied. The fragments join from
/// <c>catalog.repositories r</c> and use the aliases <c>p</c> (publication), <c>b</c> (build) and <c>v</c> (dependency version).
/// </summary>
internal static class DependencyStates
{
    public const string Joins = """
        LEFT JOIN serving.repository_publications p ON p."TenantId" = r."TenantId" AND p."RepositoryId" = r."RepositoryId"
        LEFT JOIN indexing.builds b ON b."TenantId" = r."TenantId" AND b."BuildId" = p."ServingBuildId"
        LEFT JOIN intelligence.dependency_versions v ON v."TenantId" = r."TenantId" AND v."BuildId" = p."ServingBuildId"
        """;

    /// <summary>Whether the build captured dependencies as enabled; null without a build.</summary>
    public const string Enabled = """(b."CapturedSettings" ->> 'DependenciesEnabled')::boolean""";

    /// <summary>The serving build has dependencies enabled and an applied dependency version. Null-rejecting, so it turns the joins inner.</summary>
    public static readonly string Applied = $"""{Enabled} AND v."Outcome" = {(int)Evidence.DependencyProjectionOutcome.Applied}""";

    /// <summary>
    /// The <c>WHEN</c> branches of the states before applied, each yielding the given value; a <c>CASE</c> that continues after
    /// them sees only applied serving builds.
    /// </summary>
    public static string Unapplied(int notIndexed, int disabled, int pending, int failed) => $"""
        WHEN p."ServingBuildId" IS NULL THEN {notIndexed}
        WHEN NOT COALESCE({Enabled}, false) THEN {disabled}
        WHEN v."BuildId" IS NULL THEN {pending}
        WHEN v."Outcome" = {(int)Evidence.DependencyProjectionOutcome.Failed} THEN {failed}
        """;

    /// <summary>The state as a <see cref="DependencyCoverageState"/>: an applied serving build is Scanned.</summary>
    public static readonly string State = $"""
        CASE {Unapplied((int)DependencyCoverageState.NotIndexed, (int)DependencyCoverageState.Disabled, (int)DependencyCoverageState.Pending,
            (int)DependencyCoverageState.Failed)}
        ELSE {(int)DependencyCoverageState.Scanned} END
        """;
}
