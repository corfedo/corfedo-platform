using Corfedo.Contracts.Dependencies;

namespace Corfedo.Channel.Web;

internal static class BrowserDependencyMapping
{
    private static T As<T>(Enum value) where T : struct, Enum => BrowserSearchMapping.As<T>(value);
    private static T Input<T>(Enum value) where T : struct, Enum => BrowserSearchMapping.Input<T>(value);
    private static string Id(long id) => BrowserMapping.Revision(id);

    internal static DependencyEcosystem Ecosystem(BrowserDependencyEcosystem ecosystem) => Input<DependencyEcosystem>(ecosystem);

    internal static BrowserPackageUsage Usage(GetPackageUsageResponse usage) => new()
    {
        CanonicalName = usage.CanonicalName,
        Versions = usage.Versions.Select(x => new BrowserPackageUsageVersion { Origin = As<BrowserPackageOrigin>(x.Origin), Text = x.Text, Subject = x.Subject,
            Repositories = x.Repositories, Direct = x.Direct, Transitive = x.Transitive, Unknown = x.Unknown, Instances = x.Instances,
            SourceKinds = x.SourceKinds.Select(k => k is { } kind ? As<BrowserDependencySourceKind>(kind) : (BrowserDependencySourceKind?)null).ToArray() }).ToArray(),
        AdvisoriesSupported = usage.AdvisoriesSupported, Revision = usage.Revision, UsingRepositories = usage.UsingRepositories,
        AnalysedRepositories = usage.Coverage.Analysed, SecurityReadableRepositories = usage.SecurityReadableRepositories
    };

    internal static BrowserRepositoryDependencyPage RepositoryDependencies(ListRepositoryDependenciesResponse page) => new()
    {
        State = As<BrowserDependencyCoverageState>(page.State), SecurityState = Optional<BrowserSecurityState>(page.SecurityState),
        Rows = page.Rows.Select(x => new BrowserRepositoryDependencyRow { Ecosystem = As<BrowserDependencyEcosystem>(x.Ecosystem), Name = x.Name,
            CanonicalName = x.CanonicalName, Origin = As<BrowserPackageOrigin>(x.Origin), Text = x.Text,
            ReferenceKind = Optional<BrowserDependencyReferenceKind>(x.ReferenceKind), Directness = As<BrowserDependencyDirectness>(x.Directness),
            Kind = Optional<BrowserDependencyKind>(x.Kind), Security = x.Security is { } security ? new() { Check = As<BrowserAdvisoryCheck>(security.Check),
                OpenFindings = security.OpenFindings, UncertainFindings = security.UncertainFindings, Severity = Optional<BrowserSecuritySeverity>(security.Severity),
                Subject = security.Subject, PartialOverlaps = security.PartialOverlaps } : null,
            Files = x.Files.Select(f => new BrowserRepositoryDependencyFile { Path = f.Path, Kind = As<BrowserDependencyFileKind>(f.Kind),
                Uses = f.Uses.Select(Use).ToArray(), DeclaredReason = Optional<BrowserDeclaredReason>(f.DeclaredReason) }).ToArray() }).ToArray(),
        NextCursor = page.NextCursor, Commit = page.Commit, CodeReadable = page.CodeReadable
    };

    internal static BrowserPackageSuggestion Suggestion(PackageSuggestion suggestion) => new()
    {
        Ecosystem = As<BrowserDependencyEcosystem>(suggestion.Ecosystem), CanonicalName = suggestion.CanonicalName, DisplayName = suggestion.DisplayName,
        Version = suggestion.Version, Insertion = suggestion.Insertion, Repositories = suggestion.Repositories
    };

    internal static BrowserDependencyProjectPage Projects(ListDependencyProjectsResponse page) => new()
    {
        State = As<BrowserDependencyCoverageState>(page.State), SecurityState = Optional<BrowserSecurityState>(page.SecurityState), Revision = page.Revision,
        Commit = page.Commit, CodeReadable = page.CodeReadable, Projects = page.Projects.Select(Project).ToArray(), NextCursor = page.NextCursor,
        Total = page.Total, Packages = page.Packages, WithFindings = page.WithFindings
    };

    internal static BrowserDependencyProject Project(DependencyProject project) => new()
    {
        Kind = As<BrowserDependencyProjectKind>(project.Kind), Path = project.Path, Ecosystem = As<BrowserDependencyEcosystem>(project.Ecosystem), Name = project.Name,
        Directory = project.Directory, Files = project.Files.Select(x => new BrowserDependencyProjectFile { Path = x.Path, Kind = As<BrowserDependencyFileKind>(x.Kind) }).ToArray(),
        Direct = project.Direct, Total = project.Total, DirectPackages = project.DirectPackages, PathNotRecorded = project.PathNotRecorded,
        DirectnessUnknown = project.DirectnessUnknown,
        DeclaredReason = Optional<BrowserDeclaredReason>(project.DeclaredReason),
        WithFindings = project.WithFindings, Severity = Optional<BrowserSecuritySeverity>(project.Severity)
    };

    internal static BrowserDependencyTreeRow Row(DependencyTreeRow row) => new()
    {
        Kind = As<BrowserDependencyTreeRowKind>(row.Kind), Ecosystem = As<BrowserDependencyEcosystem>(row.Ecosystem), Name = row.Name, CanonicalName = row.CanonicalName,
        Text = row.Text, ReferenceKind = Optional<BrowserDependencyReferenceKind>(row.ReferenceKind), Scope = Optional<BrowserDependencyKind>(row.Scope),
        SourceKind = Optional<BrowserDependencySourceKind>(row.SourceKind), Path = row.Path, Location = row.Location, Ordinal = row.Ordinal,
        Requirements = row.Requirements, Cycle = row.Cycle, Contexts = row.Contexts, Uses = row.Uses, Files = row.Files,
        DeclaredReason = Optional<BrowserDeclaredReason>(row.DeclaredReason),
        Security = row.Security is { } security ? new()
        {
            Check = Optional<BrowserAdvisoryCheck>(security.Check), OpenFindings = security.OpenFindings, UncertainFindings = security.UncertainFindings,
            Severity = Optional<BrowserSecuritySeverity>(security.Severity), Subject = security.Subject, Below = security.Below,
            BelowSeverity = Optional<BrowserSecuritySeverity>(security.BelowSeverity), PartialOverlaps = security.PartialOverlaps
        } : null
    };

    internal static BrowserDependencyMatches Matches(ListDependencyMatchesResponse matches) => new()
    {
        Matches = matches.Matches.Select(x => new BrowserDependencyMatch { Project = As<BrowserDependencyProjectKind>(x.Project), ProjectPath = x.ProjectPath,
            Path = x.Path.Select(Row).ToArray(), Row = Row(x.Row), Group = Optional<BrowserDependencyTreeGroup>(x.Group) }).ToArray(),
        Truncated = matches.Truncated
    };

    internal static BrowserDependencyUse Use(GetDependencyUseResponse use) => new()
    {
        Revision = use.Revision, Commit = use.Commit, CodeReadable = use.CodeReadable, Row = use.Row is { } row ? Row(row) : null,
        Project = use.Project is { } project ? Project(project) : null,
        Chains = use.Chains.Select(x => new BrowserDependencyChain { Steps = x.Steps.Select(Row).ToArray(), Contexts = x.Contexts }).ToArray(),
        OtherChains = use.OtherChains, DependsOn = use.DependsOn.Select(Row).ToArray(), RequiredBy = use.RequiredBy.Select(Row).ToArray(),
        Declarations = use.Declarations.Select(x => new BrowserDependencyDeclaration { Path = x.Path, Constraint = x.Constraint,
            Scope = Optional<BrowserDependencyKind>(x.Scope), Specification = BrowserSecurityMapping.Specification(x.Specification) }).ToArray(),
        Directness = Optional<BrowserDependencyDirectness>(use.Directness)
    };

    private static BrowserRepositoryDependencyUse Use(RepositoryDependencyUse use) => new()
    {
        Location = use.Location, Ordinal = use.Ordinal, Contexts = use.Contexts,
        Specification = use.Specification is { } specification ? BrowserSecurityMapping.Specification(specification) : null
    };

    internal static BrowserPackageDirectoryPage Directory(ListPackageDirectoryResponse page) => new()
    {
        Rows = page.Rows.Select(x => new BrowserPackageDirectoryRow { Ecosystem = As<BrowserDependencyEcosystem>(x.Ecosystem), CanonicalName = x.CanonicalName,
            Name = x.Name, Repositories = x.Repositories, Versions = x.Versions, Newest = x.Newest, OpenFindings = x.OpenFindings,
            UncertainFindings = x.UncertainFindings, Severity = Optional<BrowserSecuritySeverity>(x.Severity) }).ToArray(),
        NextCursor = page.NextCursor, Total = page.Total, AnalysedRepositories = page.Coverage.Analysed
    };

    internal static BrowserPackageUsePage Uses(ListPackageUsesResponse page) => new()
    {
        Repositories = page.Repositories.Select(x => new BrowserPackageUseRepository { RepositoryId = Id(x.RepositoryId), RepositoryName = x.RepositoryName,
            SecurityReadable = x.SecurityReadable,
            Uses = x.Uses.Select(u => new BrowserPackageUse { Path = u.Path, Origin = As<BrowserPackageOrigin>(u.Origin), Text = u.Text,
                Directness = As<BrowserDependencyDirectness>(u.Directness), Kind = Optional<BrowserDependencyKind>(u.Kind), Location = u.Location, Via = u.Via,
                Chained = u.Chained, OpenFindings = u.OpenFindings, UncertainFindings = u.UncertainFindings,
                Severity = Optional<BrowserSecuritySeverity>(u.Severity), DeclaredReason = Optional<BrowserDeclaredReason>(u.DeclaredReason),
                PartialOverlaps = u.PartialOverlaps }).ToArray() }).ToArray(),
        NextCursor = page.NextCursor, Total = page.Total, Revision = page.Revision
    };

    private static T? Optional<T>(Enum? value) where T : struct, Enum => value is null ? null : As<T>(value);
}
