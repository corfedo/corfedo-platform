using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Tests.Search.Query;

// The token boundaries and depth of each rule in the QueryLexer summary. The search page's lexer port has its own table of the same
// rules (client features/search/query/lexer.test.ts), written by hand.
[Trait("Category", "Unit")]
public sealed class QueryLexerTests
{
    private static string[] Read(string text) => [.. QueryLexer.Read(text).Select(x => $"{x.Kind}@{x.Depth} {text[x.Start..x.End]}")];

    [Fact]
    public void Parentheses_at_the_start_of_a_token_open_and_close_groups()
    {
        Assert.Equal(["Left@0 (", "Term@1 a", "Left@1 (", "Term@2 b", "Right@2 )", "Term@1 c", "Right@1 )"], Read("(a (b) c)"));
        Assert.Equal(["Left@0 (", "Term@1 a", "Right@1 )", "Left@0 (", "Filter@1 lang:go", "Right@1 )", "Term@0 x"], Read("(a)(lang:go) x"));
        Assert.Equal(["Left@0 (", "Filter@1 repo:a", "Or@1 or", "Filter@1 repo:b", "Right@1 )", "Left@0 (", "Filter@1 repo:c", "Or@1 or",
            "Filter@1 repo:d", "Right@1 )"], Read("(repo:a or repo:b)(repo:c or repo:d)"));
        Assert.Equal(["Right@0 )", "Term@0 a"], Read(") a"));
    }

    [Fact]
    public void A_closing_parenthesis_inside_a_word_closes_a_group_only_when_the_word_did_not_open_it()
    {
        Assert.Equal(["Term@0 foo(bar)", "Term@0 x)"], Read("foo(bar) x)"));
        Assert.Equal(["Left@0 (", "Term@1 foo(bar)", "Term@1 x", "Right@1 )"], Read("(foo(bar) x)"));
        Assert.Equal(["Filter@0 depends_on:maven/a:b@[1.0,2.0)", "Left@0 (", "Term@1 x", "Right@1 )"], Read("depends_on:maven/a:b@[1.0,2.0) (x)"));
        Assert.Equal(["Left@0 (", "Filter@1 file:[)]", "Term@1 x", "Right@1 )"], Read("(file:[)] x)"));
    }

    [Fact]
    public void Double_quotes_are_phrases_with_escapes_and_end_a_word()
    {
        Assert.Equal("a \"b\" \\ c", Assert.Single(QueryLexer.Read("\"a \\\"b\\\" \\\\ c\"")).Text);
        Assert.Equal("eng\\Versions.props", Assert.Single(QueryLexer.Read("\"eng\\Versions.props\"")).Text);
        Assert.Equal(["a\\", "b"], QueryLexer.Read("\"a\\\\\" b").Select(x => x.Text));
        Assert.Equal(["Term@0 a", "Term@0 \"b c\"", "Term@0 d"], Read("a\"b c\" d"));
        Assert.Equal(["Term@0 \"open", "Term@0 x"], Read("\"open x"));
        Assert.NotNull(QueryLexer.Read("\"open x")[0].Problem);
    }

    [Fact]
    public void Single_quotes_are_part_of_words() =>
        Assert.Equal(["Term@0 'retry", "Term@0 policy'", "Term@0 what's", "Term@0 'static", "Term@0 impl<'a>", "Left@0 (", "Term@1 'x'", "Right@1 )"],
            Read("'retry policy' what's 'static impl<'a> ('x')"));

    [Fact]
    public void A_regex_ends_at_a_slash_before_whitespace_a_closing_parenthesis_or_the_end()
    {
        Assert.Equal(["Term@0 /fn spawn/", "Term@0 /a[/]b/", "Right@0 )", "Term@0 /usr/lib", "Term@0 /x"], Read("/fn spawn/ /a[/]b/) /usr/lib /x"));
        Assert.Equal([(true, "fn spawn"), (true, "a/b")], QueryLexer.Read("/fn spawn/ /a\\/b/").Select(x => (x.Regex, x.Text)));
    }

    // A character class that never closes hides no slash and takes no whitespace: the regex ends at its first closing slash, a
    // slash word and a regex filter value end at whitespace, and the operands after them stay operands.
    [Fact]
    public void An_unclosed_character_class_does_not_take_the_rest_of_the_query()
    {
        Assert.Equal([(true, "["), (false, "foo")], QueryLexer.Read("/[/ foo").Select(x => (x.Regex, x.Text)));
        Assert.Equal(["Term@0 /[a-z/", "Filter@0 lang:rust"], Read("/[a-z/ lang:rust"));
        Assert.Equal([(true, "[^/ ]+\\.rs"), (false, "x")], QueryLexer.Read("/[^/ ]+\\.rs/ x").Select(x => (x.Regex, x.Text)));
        Assert.Equal([(false, "/a[b"), (false, "c")], QueryLexer.Read("/a[b c").Select(x => (x.Regex, x.Text)));
        Assert.Equal(["Term@0 /a[b c]d", "Term@0 e"], Read("/a[b c]d e"));
        Assert.Equal(["Filter@0 file:[a-z", "Filter@0 lang:rust"], Read("file:[a-z lang:rust"));
    }

    [Fact]
    public void Known_names_start_filters_in_any_letter_case_and_one_letter_aliases_in_lowercase()
    {
        Assert.Equal(["Term@0 C:\\Users\\x", "Filter@0 Lang:go", "Term@0 F:x", "Filter@0 f:x", "Term@0 rev:main"], Read("C:\\Users\\x Lang:go F:x f:x rev:main"));
        var tokens = QueryLexer.Read("Lang:go -repo:docs repo: x");
        Assert.Equal(("language", "go", false), (tokens[0].Filter!.Name, tokens[0].Text, tokens[0].Negated));
        Assert.Equal(("repo", "docs", true), (tokens[1].Filter!.Name, tokens[1].Text, tokens[1].Negated));
        Assert.Equal((QueryTokenKind.Term, "repo:"), (tokens[2].Kind, tokens[2].Text));
    }

    [Fact]
    public void Filter_values_are_quoted_regex_or_words()
    {
        Assert.Equal(("Back end", true), (QueryLexer.Read("context:\"Back end\" x")[0].Text, QueryLexer.Read("context:\"Back end\" x")[0].Quoted));
        // An unterminated quoted value runs to the end of the text, which no other token then covers.
        Assert.Equal(["Filter@0 context:\"Back end x"], Read("context:\"Back end x"));
        Assert.Equal(["Filter@0 content:/a repo:^x$ b/", "Term@0 foo"], Read("content:/a repo:^x$ b/ foo"));
        Assert.Equal(["Filter@0 file:foo\\ bar", "Term@0 baz"], Read("file:foo\\ bar baz"));
        Assert.Equal(["Filter@0 lang:foo\\", "Term@0 bar"], Read("lang:foo\\ bar"));
    }

    [Fact]
    public void And_or_and_not_are_operators_in_any_letter_case() =>
        Assert.Equal([QueryTokenKind.Term, QueryTokenKind.Or, QueryTokenKind.Term, QueryTokenKind.And, QueryTokenKind.Term, QueryTokenKind.Not, QueryTokenKind.Term],
            QueryLexer.Read("a OR b and c Not d").Select(x => x.Kind));

    // With negated operands a - directly before a phrase, a regex or an opening parenthesis negates it; elsewhere, a single quote
    // included, it starts a word, as it does in every position without them.
    [Fact]
    public void Negated_operands_take_the_minus_before_phrases_regexes_and_groups()
    {
        const string text = "-\"a b\" -/c d/ -(e) -f -/g -'h i'";
        Assert.Equal(["Term@0 -\"a b\" -", "Term@0 -/c d/ -", "Left@0 -( -", "Term@1 e +", "Right@1 ) +", "Term@0 -f +", "Term@0 -/g +", "Term@0 -'h +", "Term@0 i' +"],
            QueryLexer.Read(text, negatedOperands: true).Select(x => $"{x.Kind}@{x.Depth} {text[x.Start..x.End]} {(x.Negated ? "-" : "+")}"));
        Assert.Equal(["Term@0 -", "Term@0 \"a b\"", "Term@0 -/c", "Term@0 d/", "Term@0 -(e)", "Term@0 -f", "Term@0 -/g", "Term@0 -'h", "Term@0 i'"], Read(text));
    }

    [Fact]
    public void Tokens_split_at_dotnet_whitespace()
    {
        Assert.Equal(["Term@0 a", "Term@0 b"], Read("a\u0085b"));
        Assert.Equal(["Term@0 a\uFEFFb"], Read("a\uFEFFb"));
    }
}
