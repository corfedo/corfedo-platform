using Corfedo.Features.Search.Query;
using Corfedo.Tools;

namespace Corfedo.Features.Tests.Search.Query;

// The complete queries that search_code shows a model, in its query parameter's description and in its guidance line, are queries the
// search grammar accepts.
[Trait("Category", "Unit")]
public sealed class ToolQueryExamplesTests
{
    private static readonly string Texts =
        ToolCatalog.Get(ToolCatalog.SearchCode).Schema.GetProperty("properties").GetProperty("query").GetProperty("description").GetString()
        + "\n" + ToolGuidance.Lines.Single(x => x.Tool == ToolCatalog.SearchCode).Line;

    [Theory]
    [InlineData("retry file:^src/")]
    [InlineData("\"retry\" file:^src/")]
    [InlineData("\"DefaultTimeout\" file:^src/")]
    [InlineData("(\"retry\" OR \"backoff\") file:^(lib|pkg)/")]
    [InlineData("\"retry\" -file:\\.md$")]
    [InlineData("/Require\\w+/ lang:csharp")]
    [InlineData("\"ID\" case:yes")]
    [InlineData("\"NpgsqlConnection\" depends_on:nuget/Npgsql")]
    [InlineData("\"merge\" depends_on:npm/lodash@<4.17.21")]
    [InlineData("\"get\" (depends_on:npm/axios OR depends_on:npm/got)")]
    [InlineData("\"parse\" affected_by:GHSA-xxxx-xxxx-xxxx")]
    [InlineData("\"NpgsqlConnection\" select:repo")]
    public void A_query_shown_to_a_model_parses(string query)
    {
        Assert.Contains(query, Texts);
        CodeQueryParser.Parse(query);
    }
}
