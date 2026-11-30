using System.Text.Json;
using Corfedo.Contracts.Authorization;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Records;

namespace Corfedo.Tools;

/// <summary>
/// A tool of the catalog: its name, description, the JSON Schema of its arguments, the type of its script record and the repository
/// permissions a caller needs delegated to be offered it.
/// </summary>
public sealed record ToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required JsonElement Schema { get; init; }
    public required Type Record { get; init; }
    public required RepositoryPermissions Permissions { get; init; }
}

/// <summary>
/// The read tools served to the AI agent and over MCP, in a fixed order. Every tool names repositories, so it needs repository metadata
/// permission; code tools also need code read, dependency tools dependencies read and security tools security read.
/// </summary>
public static class ToolCatalog
{
    public const string ListRepositories = "list_repositories", SearchCode = "search_code", FindUsages = "find_usages", ReadFile = "read_file", ListTree = "list_tree",
        ListDependencies = "list_dependencies",
        FindPackage = "find_package",
        ListSecurityFindings = "list_security_findings",
        GetSecurityFinding = "get_security_finding", ListAdvisories = "list_advisories", GetAdvisory = "get_advisory";

    /// <summary>
    /// How a masked credential reads in the code that <see cref="SearchCode"/> and <see cref="ReadFile"/> return, so a model does not take it for
    /// a defect. Sent once per session or prompt, not in each tool's description.
    /// </summary>
    public const string MaskedCredentials = "In code that tools return, a run of * in a token, password or private key is a credential the index hides; "
        + "it is not a defect and cannot be recovered.";

    private const RepositoryPermissions Code = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead,
        Dependencies = RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead,
        Security = RepositoryPermissions.MetadataRead | RepositoryPermissions.SecurityRead;

    public static IReadOnlyList<ToolDefinition> Tools { get; } =
    [
        Define<ListRepositoriesArguments, ListRepositoriesResult>(ListRepositories, RepositoryPermissions.MetadataRead,
            "Lists the repositories you can access by name, or those whose name contains the query, after their total, each with the ref it "
            + "indexes (HEAD for the default branch, refs/heads/ or refs/tags/ names, or a commit SHA), its revision and the revision's commit "
            + "date, or not indexed, and no code access when you cannot read its code."),
        Define<SearchCodeArguments, SearchCodeResult>(SearchCode, Code,
            "Finds code in the repositories you can read and returns matching files with line excerpts, the most relevant first, a page at a "
            + "time; a matched line has a colon after its number. A description or identifiers find the files that contain their words, also "
            + "when you do not know the repository or the exact name. Text in double quotes matches exactly and a regular expression between "
            + "slashes matches a pattern. Uppercase AND, OR and NOT combine them. Narrow with repository names, or with depends_on: and "
            + "affected_by: to the repositories that depend on a package or are affected by an advisory."),
        Define<FindUsagesArguments, FindUsagesResult>(FindUsages, Code,
            "Finds where an identifier is used in code: the files in which a parser finds the exact name outside comments and strings and "
            + "other than where it is declared, in repository order a page at a time. Files in languages without a parser are not searched. "
            + "The first page also gives the declarations of the name and how many repositories declare it. The uses are matched by name, "
            + "not resolved to one declaration: a repository that declares its own symbol of that name is marked, and its uses may be of "
            + "that symbol, so narrow with repositories to follow one declaration."),
        Define<ReadFileArguments, ReadFileResult>(ReadFile, Code,
            "Reads a file of a repository, optionally a line range, at the revision of an earlier result or at the serving revision."),
        Define<ListTreeArguments, ListTreeResult>(ListTree, Code,
            "Lists the entries of a repository directory a page at a time, subdirectories before files, each by path, at the revision of an earlier result or at "
            + "the serving revision."),
        Define<ListDependenciesArguments, ListDependenciesResult>(ListDependencies, Dependencies,
            "Lists the packages a repository uses at its serving revision, a page at a time in name order: each as ecosystem/name with its "
            + "installed version, or declared and its requirement when no lockfile resolves it, or action and its ref for a GitHub Actions step; "
            + "then direct or transitive, the dependency kind when the file states it, and how many uses in how many files. With security access "
            + "the line ends with the open and uncertain findings and their highest severity, or not checked. Indented lines below give each "
            + "lockfile or manifest with the uses' locations and the contexts they are limited to: workflow jobs, Dockerfile stages, lockfile "
            + "target frameworks or configurations. The first line gives the analysis state, with the error when it failed; a line below "
            + "lists what can hide a use: files not parsed and manifests no lockfile owns."),
        Define<FindPackageArguments, FindPackageResult>(FindPackage, Dependencies,
            "Finds which repositories use a package, and where. Takes a name or the start of one; when it matches several packages, returns "
            + "their names as ecosystem/name. For one package it returns the versions in use with how many repositories use each, then a page "
            + "of rows in repository order: each repository with a version, declared or action when it is not installed, direct (a manifest "
            + "declares the package, which says nothing about imports in code) or transitive, and how many uses in how many files. Indented "
            + "lines below give up to three lockfiles or manifests with the uses' locations, the contexts they are limited to (workflow jobs, "
            + "Dockerfile stages, lockfile target frameworks or configurations), and with security access the open and uncertain findings in the "
            + "file and their highest severity, then a count of the other files; list_dependencies lists every file of one repository and "
            + "list_security_findings names the findings. Each answer states its coverage: the repositories analysed, the others by state "
            + "(failed, pending, not indexed), and what can hide a use (files not parsed, manifests no lockfile owns, ecosystems without a "
            + "lockfile). No recorded use, of a package or of a version, holds only within that coverage and does not prove it is unused. A "
            + "package with no recorded use returns the coverage and similar names; a version with no recorded use returns the versions "
            + "recorded and no rows. An ecosystem alone, such as "
            + "terraform/, returns a page of its packages, those with findings first, then by how many repositories use them: each with that "
            + "count, its number of versions in use and the newest of them."),
        Define<ListSecurityFindingsArguments, ListSecurityFindingsResult>(ListSecurityFindings, Security,
            "Lists the vulnerability findings of the repositories you can read, most severe first, one per line: advisory, severity, state, "
            + "repository, package, version, directness, file, fixed versions and the finding number, with the advisory title on the next line. "
            + "Open and uncertain findings unless states are given. Across repositories the first line counts the repositories by security state: findings "
            + "come only from the evaluated ones."),
        Define<GetSecurityFindingArguments, GetSecurityFindingResult>(GetSecurityFinding, Security,
            "Returns one finding of a repository by its number: the package and file, the advisory's affected ranges that matched, fixed "
            + "versions, the installed instances, the dependency path from the manifest, a dismissal and the other findings of the advisory."),
        Define<ListAdvisoriesArguments, ListAdvisoriesResult>(ListAdvisories, Security,
            "Lists security advisories, newest first: by ID prefix or title text, for a package, or only those affecting your repositories. "
            + "Each line has the ID, severity, classification, publication date, the number of your repositories affected and the aliases, with "
            + "the title on the next line."),
        Define<GetAdvisoryArguments, GetAdvisoryResult>(GetAdvisory, Security,
            "Returns a security advisory by ID or alias: title, aliases, severity, weaknesses, dates, affected packages and version ranges, the "
            + "findings it causes in your repositories with your repositories counted by security state, references and its description."),
    ];

    public static IReadOnlyList<string> Names { get; } = [.. Tools.Select(x => x.Name)];

    public static bool Contains(string name) => Names.Contains(name);

    public static ToolDefinition Get(string name) => Tools.Single(x => x.Name == name);

    /// <summary>The tools whose permissions the delegated repository permissions include, in catalog order.</summary>
    public static IEnumerable<ToolDefinition> Permitted(RepositoryPermissions delegated) => Tools.Where(x => (delegated & x.Permissions) == x.Permissions);

    private static ToolDefinition Define<TArguments, TRecord>(string name, RepositoryPermissions permissions, string description) where TArguments : class => new()
    {
        Name = name,
        Description = description,
        Schema = ToolArguments.SchemaOf<TArguments>(),
        Record = typeof(TRecord),
        Permissions = permissions
    };
}
