using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Prompts;

/// <summary>A run's catalog tools follow its profile and its delegated repository permissions; its file tools follow its profile and its conversation.</summary>
[Trait("Category", "Unit")]
public sealed class RunToolsTests
{
    private static readonly string[] Profile = [.. CoreTools.ProfileTools];

    private static Func<RepositoryPermissions, bool> Delegating(RepositoryPermissions delegated) => required => (delegated & required) == required;

    private static string[] Offered(RepositoryPermissions delegated) =>
        [.. RunTools.Select([.. Profile.Except(["files"])], null, Delegating(delegated), delegation: false, hasFiles: false).Select(x => x.Declaration.Name)];

    // Dependency tools need dependencies read and security tools security read, each with metadata read; list_repositories comes with any of them.
    [Fact]
    public void Tools_are_offered_when_their_permissions_are_delegated()
    {
        const RepositoryPermissions code = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead;
        Assert.Equal(["list_repositories", "search_code", "find_usages", "read_file", "list_tree", "run_script"], Offered(code));
        Assert.Equal(["list_repositories", "list_dependencies", "find_package", "run_script"],
            Offered(RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead));
        Assert.Equal(["list_repositories", "list_security_findings", "get_security_finding", "list_advisories", "get_advisory", "run_script"],
            Offered(RepositoryPermissions.MetadataRead | RepositoryPermissions.SecurityRead));
        Assert.Equal(["list_repositories", "search_code", "find_usages", "read_file", "list_tree", "list_dependencies", "find_package", "list_security_findings",
            "get_security_finding", "list_advisories", "get_advisory", "run_script"], Offered(RepositoryPermissions.ActiveAll));
        Assert.Empty(Offered(RepositoryPermissions.SecurityRead));
    }

    // A fresh subagent is not offered return_artifact, and at the maximum depth not delegate; client tools stay.
    [Fact]
    public void Subagent_compositions_leave_out_return_artifact_and_at_the_last_level_delegate()
    {
        var main = RunTools.Select(Profile, null, Delegating(RepositoryPermissions.ActiveAll), delegation: true, hasFiles: false);
        string[] Names(AgentComposition composition) => [.. RunTools.Subagent(main, composition).Select(x => x.Declaration.Name)];
        Assert.Contains("return_artifact", main.Select(x => x.Declaration.Name));
        Assert.Equal(main.Select(x => x.Declaration.Name).Where(x => x != "return_artifact"), Names(AgentComposition.Subagent));
        Assert.Equal(main.Select(x => x.Declaration.Name).Where(x => x is not "return_artifact" and not "delegate"), Names(AgentComposition.LastLevelSubagent));
    }

    // A run holds what its tools need; search_code and find_usages add the delegated reads of depends_on: and affected_by:.
    [Fact]
    public void A_run_holds_the_permissions_of_its_tools()
    {
        var all = Delegating(RepositoryPermissions.ActiveAll);
        var dependencies = RunTools.Select(Profile, ["find_package"], all, delegation: false, hasFiles: false);
        Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead, RunTools.Permissions(dependencies, all));
        var reads = RunTools.Select(Profile, ["read_file", "get_advisory"], all, delegation: false, hasFiles: false);
        Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.SecurityRead, RunTools.Permissions(reads, all));
        foreach (var tool in new[] { "search_code", "find_usages" })
            Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.DependenciesRead | RepositoryPermissions.SecurityRead,
                RunTools.Permissions(RunTools.Select(Profile, [tool], all, delegation: false, hasFiles: false), all));
        Assert.Equal(RepositoryPermissions.None, RunTools.Permissions(RunTools.Select(Profile, ["delegate"], all, delegation: true, hasFiles: false), all));
    }

    // run_script comes only with a catalog tool besides list_repositories; its description declares the records of the run's catalog tools, and
    // the search example only with search_code.
    [Fact]
    public void Scripts_are_offered_with_a_catalog_tool_and_declare_its_records()
    {
        var all = Delegating(RepositoryPermissions.ActiveAll);
        Assert.Empty(RunTools.Select(Profile, ["run_script"], all, delegation: false, hasFiles: false));
        Assert.Equal(["delegate"], RunTools.Select(Profile, ["run_script", "delegate"], all, delegation: true, hasFiles: false).Select(x => x.Declaration.Name));
        // The tool itself needs no permission; a run without the catalog tool's permissions has no scripts either.
        Assert.Empty(RunTools.Select(Profile, ["run_script", "find_package"], Delegating(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead),
            delegation: false, hasFiles: false));

        var packages = RunTools.Select(Profile, ["run_script", "find_package"], all, delegation: false, hasFiles: false);
        Assert.Equal(["list_repositories", "find_package", "run_script"], packages.Select(x => x.Declaration.Name));
        Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead, RunTools.Permissions(packages, all));
        var described = packages[^1].Declaration.Description!;
        Assert.Contains("\nfind_package: { ", described);
        Assert.Contains("\nlist_repositories: { ", described);
        Assert.DoesNotContain("search_code:", described);
        Assert.DoesNotContain("Example:", described);
        Assert.Contains("Example:", RunTools.Select(Profile, ["run_script", "search_code"], all, delegation: false, hasFiles: false)[^1].Declaration.Description);
    }

    // The files switch offers every file tool, also without a catalog tool; without it, a conversation with files gets the read tools. Scripts
    // reach the files as the run's file tools do, and their description declares the file operations.
    [Fact]
    public void File_tools_follow_the_files_switch_and_the_conversations_files()
    {
        var all = Delegating(RepositoryPermissions.ActiveAll);
        string[] Names(IReadOnlyList<string>? requested, bool hasFiles) =>
            [.. RunTools.Select(Profile, requested, all, delegation: false, hasFiles).Select(x => x.Declaration.Name)];
        Assert.Equal(["files_list", "files_read", "files_write", "files_edit", "return_artifact"], Names(["files"], hasFiles: false));
        Assert.Empty(Names(["delegate"], hasFiles: false));
        Assert.Equal(["files_list", "files_read"], Names(["delegate"], hasFiles: true));
        Assert.Equal(["list_repositories", "read_file", "files_list", "files_read"], Names(["read_file"], hasFiles: true));

        var writing = RunTools.Select(Profile, ["run_script", "read_file", "files"], all, delegation: false, hasFiles: false);
        var script = writing.Single(x => x.Declaration.Name == "run_script").Declaration.Description!;
        Assert.Contains("interface Files {\nlist: ", script);
        Assert.Contains("\nedit: ", script);
        var reading = RunTools.Select(Profile, ["run_script", "read_file"], all, delegation: false, hasFiles: true);
        var readOnly = reading.Single(x => x.Declaration.Name == "run_script").Declaration.Description!;
        Assert.Contains("\nread: ", readOnly);
        Assert.DoesNotContain("\nwrite: ", readOnly);
        Assert.DoesNotContain("Files", RunTools.Select(Profile, ["run_script", "read_file"], all, delegation: false, hasFiles: false)[^1].Declaration.Description);
    }
}
