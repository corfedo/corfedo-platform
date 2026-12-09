using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Tools.Arguments;

namespace Corfedo.Tools.Tests.Arguments;

/// <summary>The catalog's tools, their argument schemas and strict argument binding.</summary>
[Trait("Category", "Unit")]
public sealed class ToolArgumentsTests
{
    [Fact]
    public void The_catalog_holds_the_code_dependency_and_security_tools_with_snake_case_arguments()
    {
        Assert.Equal(["list_repositories", "search_code", "find_usages", "read_file", "list_tree", "list_dependencies", "find_package", "list_security_findings",
            "get_security_finding", "list_advisories", "get_advisory"], ToolCatalog.Names);
        string[] Properties(string name) => [.. ToolCatalog.Get(name).Schema.GetProperty("properties").EnumerateObject().Select(x => x.Name)];
        Assert.Equal(["query", "continuation"], Properties("list_repositories"));
        Assert.Equal(["query", "repositories", "limit", "continuation"], Properties("search_code"));
        Assert.Equal(["name", "repositories", "scope", "language", "path", "limit", "continuation"], Properties("find_usages"));
        Assert.Equal(["repository", "path", "revision", "start_line", "end_line"], Properties("read_file"));
        Assert.Equal(["repository", "directory", "revision", "limit", "continuation"], Properties("list_tree"));
        Assert.Equal(["repository", "query", "limit", "continuation"], Properties("list_dependencies"));
        Assert.Equal(["package", "version", "limit", "continuation"], Properties("find_package"));
        Assert.Equal(["repository", "package", "advisory", "severities", "states", "limit", "continuation"], Properties("list_security_findings"));
        Assert.Equal(["repository", "finding"], Properties("get_security_finding"));
        Assert.Equal(["query", "package", "severities", "affected", "limit", "continuation"], Properties("list_advisories"));
        Assert.Equal(["advisory"], Properties("get_advisory"));
        Assert.All(ToolCatalog.Tools, x => Assert.False(x.Schema.GetProperty("additionalProperties").GetBoolean()));
        // Enumerated values are listed in the schema, so clients and models see the choices.
        Assert.Equal(["critical", "high", "medium", "low", "none", "unknown"], ToolCatalog.Get("list_advisories").Schema.GetProperty("properties")
            .GetProperty("severities").GetProperty("items").GetProperty("enum").EnumerateArray().Select(x => x.GetString()));
    }

    // Code tools need code read, dependency tools dependencies read and security tools security read, each with metadata read.
    [Fact]
    public void Tools_are_permitted_by_the_delegated_repository_permissions()
    {
        static string[] Permitted(RepositoryPermissions permissions) => [.. ToolCatalog.Permitted(permissions).Select(x => x.Name)];
        Assert.Equal(["list_repositories"], Permitted(RepositoryPermissions.MetadataRead));
        Assert.Equal(["list_repositories", "search_code", "find_usages", "read_file", "list_tree"], Permitted(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead));
        Assert.Equal(["list_repositories", "list_dependencies", "find_package"], Permitted(RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead));
        Assert.Equal(["list_repositories", "list_security_findings", "get_security_finding", "list_advisories", "get_advisory"],
            Permitted(RepositoryPermissions.MetadataRead | RepositoryPermissions.SecurityRead));
        Assert.Empty(Permitted(RepositoryPermissions.SecurityRead));
        Assert.Equal(ToolCatalog.Names, Permitted(RepositoryPermissions.ActiveAll));
    }

    // Unknown and missing arguments and values out of bounds are rejected, not clamped; messages name the parameter where the binder knows it.
    [Theory]
    [InlineData("""{"query":"x","limit":21}""", "limit")]
    [InlineData("""{"query":"x","limit":0}""", "limit")]
    [InlineData("""{"query":""}""", "query")]
    [InlineData("""{"query":"x","next":"a"}""", "at $.next. The parameters are query (required), repositories, limit, continuation.")]
    [InlineData("""{"limit":5}""", "The parameters are query (required), repositories, limit, continuation.")]
    [InlineData("""[]""", "parameters")]
    public void Invalid_arguments_fail_with_a_message_the_model_can_correct_from(string arguments, string named)
    {
        var failure = Assert.Throws<OperationFailure>(() => ToolArguments.Read<SearchCodeArguments>(arguments));
        Assert.Equal(FailureCode.InvalidArgument, failure.Code);
        Assert.Contains(named, failure.Message);
    }

    [Fact]
    public void Arguments_bind_by_their_snake_case_names() =>
        Assert.Equal(("a/b", "src/x.cs", 3, 9), ToolArguments.Read<ReadFileArguments>("""{"repository":"a/b","path":"src/x.cs","start_line":3,"end_line":9}""")
            is var x ? (x.Repository, x.Path, x.StartLine, x.EndLine) : default);
}
