using static Corfedo.Testing.Application.Search.ExecutionRoutes;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Unit")]
public sealed class ModuleRankingRunTests
{
    // A search runs the rounds only in the rounds mode, over several groups, for a file projection whose query may have a module text,
    // however many groups it has.
    [Theory]
    [InlineData("rounds", true)] [InlineData("old-node", false)] [InlineData("one-group", false)] [InlineData("repositories", false)]
    [InlineData("file-names", true)] [InlineData("no-module-text", false)] [InlineData("many-groups", true)]
    public void Rounds_run_only_for_several_groups_and_a_possible_module_text(string shape, bool run)
    {
        var groups = shape switch { "one-group" => 1, "many-groups" => 257, _ => 3 };
        var snapshot = Snapshot([.. Enumerable.Range(1, groups).Select(i => Route(i, [shape == "old-node" && i == 2 ? Node("n2") : Serving("n" + i)]))]);
        var query = shape == "no-module-text" ? new SearchAst { Literal = new() { Text = "needle" } } : Text("retry budget");
        var type = shape switch { "repositories" => SearchResultType.Repository, "file-names" => SearchResultType.FileName, _ => SearchResultType.FileMatch };
        using var budget = Budget();
        var plan = SearchExecutionGroups.Create(snapshot, new(), budget, new TreeSearch(query, new() { ResultType = type, PageSize = 20 }));
        Assert.Equal(groups, plan.Groups.Count); Assert.Equal(shape != "old-node", plan.RoundsMode);
        Assert.Equal(run, plan.RunsRankingRounds);
    }

    // The engine derives a module text from two contributors outside a negation: words of text nodes and content literals. The rounds are
    // skipped only for a tree without a text node outside a negation and with at most one content literal there.
    [Theory]
    [InlineData("match-all", false)] [InlineData("literal", false)] [InlineData("content-literal", false)] [InlineData("text", true)]
    [InlineData("two-literals", true)] [InlineData("literal-or-literal", true)] [InlineData("unset-field-literals", true)]
    [InlineData("literal-and-path-literal", false)] [InlineData("literal-and-regex", false)] [InlineData("literal-and-filter", false)]
    [InlineData("negated-text", false)] [InlineData("negated-literal", false)] [InlineData("doubly-negated-text", false)]
    [InlineData("text-under-or", true)]
    public void Only_a_tree_that_certainly_has_no_module_text_skips_the_rounds(string tree, bool rounds)
    {
        var query = tree switch
        {
            "match-all" => new SearchAst { MatchAll = new() },
            "literal" => Literal("needle"),
            "content-literal" => Literal("needle", QueryField.Content),
            "text" => Text("retry"),
            "two-literals" => And(Literal("Retry"), Literal("Budget", QueryField.Content)),
            "literal-or-literal" => Or(Literal("Retry"), Literal("Retry")),
            "unset-field-literals" => And(Literal("Retry", QueryField.Unspecified), Literal("Budget")),
            "literal-and-path-literal" => And(Literal("Retry"), Literal("src", QueryField.Path), Literal("cs", QueryField.Extension),
                Literal("Budget", QueryField.SymbolName), Literal("rust", QueryField.Language), Literal("main.rs", QueryField.Filename)),
            "literal-and-regex" => And(Literal("Retry"), new SearchAst { Regex = new() { Pattern = "Budget" } }),
            "literal-and-filter" => And(Literal("Retry"), new SearchAst { Filter = new() { PathGlob = "*.rs" } }),
            "negated-text" => And(Literal("Retry"), Not(Text("budget"))),
            "negated-literal" => And(Literal("Retry"), Not(Literal("Budget"))),
            "doubly-negated-text" => And(Literal("Retry"), Not(Not(Text("budget")))),
            _ => Or(Literal("Retry"), And(new SearchAst { MatchAll = new() }, Text("budget")))
        };
        Assert.Equal(rounds, new TreeSearch(query, new() { ResultType = SearchResultType.FileMatch, PageSize = 20 }).NeedsModuleRanking);
        Assert.False(new TreeSearch(query, new() { ResultType = SearchResultType.Repository, PageSize = 20 }).NeedsModuleRanking);
    }

    private static SearchAst Text(string text) => new() { Text = new() { Text = text } };
    private static SearchAst Literal(string text, QueryField? field = null)
    {
        var literal = new LiteralNode { Text = text };
        if (field is { } value) literal.Field = value;
        return new() { Literal = literal };
    }
    private static SearchAst And(params SearchAst[] children) => new() { AndNode = new() { Children = { children } } };
    private static SearchAst Or(params SearchAst[] children) => new() { OrNode = new() { Children = { children } } };
    private static SearchAst Not(SearchAst inner) => new() { NotNode = new() { Inner = inner } };
    private static EngineReadNode Serving(string id) => Node(id) with { ServesRankingRounds = true };
    private static ReadBudget Budget() => new(new() { Deadline = TimeSpan.FromMinutes(1), MaximumDeadline = TimeSpan.FromMinutes(1) }, null, null, CancellationToken.None);
}
