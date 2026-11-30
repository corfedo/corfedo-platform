using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Tests.Search.Query;

// The search grammar: runs and their text nodes, operators, filters around OR, minus, parentheses, exact forms, pattern types, scope
// and options, and result types, each pinned with query texts and the trees they parse to.
[Trait("Category", "Unit")]
public sealed class CodeQueryGrammarTests
{
    // The clauses of a run are combined by AND. Its bare words that are not negated, in order and wherever they stand, are one text node,
    // which stands where the first of them does; words joined by an explicit operator are separate text nodes.
    [Theory]
    [InlineData("retry", "text(retry)")]
    [InlineData("handle \"RetryPolicy\" timeouts", "and(text(handle timeouts), \"RetryPolicy\")")]
    [InlineData("retry lang:go backoff", "and(text(retry backoff), lang:go)")]
    [InlineData("lang:go retry backoff", "and(lang:go, text(retry backoff))")]
    [InlineData("retry AND backoff", "and(text(retry), text(backoff))")]
    [InlineData("retry backoff AND jitter lang:go", "and(text(retry backoff), text(jitter), lang:go)")]
    public void A_run_s_bare_words_are_one_text_node(string text, string expected) => Assert.Equal(expected, Parse(text));

    // A negated word, or a negated group of bare words, is its own text node under NOT.
    [Theory]
    [InlineData("retry NOT backoff", "and(text(retry), not(text(backoff)))")]
    [InlineData("NOT backoff retry jitter", "and(not(text(backoff)), text(retry jitter))")]
    [InlineData("retry NOT (backoff jitter)", "and(text(retry), not(text(backoff jitter)))")]
    [InlineData("retry -(backoff jitter)", "and(text(retry), not(text(backoff jitter)))")]
    [InlineData("retry not (backoff jitter)", "and(text(retry), not(text(backoff jitter)))")]
    [InlineData("retry -(backoff \"jitter\")", "and(text(retry), not(and(text(backoff), \"jitter\")))")]
    public void Negated_words_and_word_groups_are_text_nodes_under_not(string text, string expected) => Assert.Equal(expected, Parse(text));

    // Parentheses group. A group that holds only bare words and is not negated is read as its words in the enclosing run.
    [Theory]
    [InlineData("retry (backoff jitter) policy", "text(retry backoff jitter policy)")]
    [InlineData("retry ((backoff) jitter)", "text(retry backoff jitter)")]
    [InlineData("(retry backoff)", "text(retry backoff)")]
    [InlineData("lang:go (retry backoff) \"x\"", "and(lang:go, text(retry backoff), \"x\")")]
    [InlineData("retry (backoff \"jitter\")", "and(text(retry), and(text(backoff), \"jitter\"))")]
    [InlineData("retry (backoff AND jitter)", "and(text(retry), and(text(backoff), text(jitter)))")]
    [InlineData("retry (backoff OR jitter)", "and(text(retry), or(text(backoff), text(jitter)))")]
    public void Groups_of_bare_words_are_read_into_the_enclosing_run(string text, string expected) => Assert.Equal(expected, Parse(text));

    // Uppercase AND, OR and NOT are operators; NOT binds tighter than AND, AND tighter than OR.
    [Theory]
    [InlineData("retry OR backoff", "or(text(retry), text(backoff))")]
    [InlineData("a OR b c AND d", "or(text(a), and(text(b c), text(d)))")]
    [InlineData("a b OR NOT c d", "or(text(a b), and(not(text(c)), text(d)))")]
    [InlineData("a AND NOT b OR c", "or(and(text(a), not(text(b))), text(c))")]
    public void Uppercase_operators_and_precedence(string text, string expected) => Assert.Equal(expected, Parse(text));

    // Lowercase and and or are operators between two clauses that are not bare words (a phrase, a regex, a filter, a scope union, a
    // group, or one of them negated), lowercase not directly before such a clause; elsewhere they are words. Other letter cases than
    // uppercase follow the lowercase rule.
    [Theory]
    [InlineData("retry or backoff", "text(retry or backoff)")]
    [InlineData("retry and backoff not jitter", "text(retry and backoff not jitter)")]
    [InlineData("not retry", "text(not retry)")]
    [InlineData("and retry", "text(and retry)")]
    [InlineData("retry or", "text(retry or)")]
    [InlineData("retry Or backoff", "text(retry Or backoff)")]
    [InlineData("/a/ or foo", "and(/a/, text(or foo))")]
    [InlineData("foo or /a/", "and(text(foo or), /a/)")]
    [InlineData("\"retry\" or NOT backoff", "and(\"retry\", text(or), not(text(backoff)))")]
    [InlineData("\"retry\" or \"backoff\"", "or(\"retry\", \"backoff\")")]
    [InlineData("lang:go or lang:rust", "or(lang:go, lang:rust)")]
    [InlineData("(retry backoff) or (jitter delay)", "or(text(retry backoff), text(jitter delay))")]
    [InlineData("\"retry\" and -\"backoff\"", "and(\"retry\", not(\"backoff\"))")]
    [InlineData("\"retry\" or not \"backoff\"", "or(\"retry\", not(\"backoff\"))")]
    [InlineData("-file:test or NOT lang:go", "or(not(file:/test/), not(lang:go))")]
    [InlineData("retry not \"backoff\"", "and(text(retry), not(\"backoff\"))")]
    [InlineData("retry not lang:go", "and(text(retry), not(lang:go))")]
    public void Lowercase_operators_stand_only_between_clauses_that_are_not_bare_words(string text, string expected) =>
        Assert.Equal(expected, Parse(text));

    // Only uppercase is an unconditional operator and only lowercase follows the contextual rule; any other spelling is a word.
    [Theory]
    [InlineData("\"retry\" Or /backoff/", "and(\"retry\", text(Or), /backoff/)")]
    [InlineData("lang:go And lang:rust", "and(lang:go, text(And), lang:rust)")]
    [InlineData("retry Not \"backoff\"", "and(text(retry Not), \"backoff\")")]
    [InlineData("\"retry\" or Not \"backoff\"", "and(\"retry\", text(or Not), \"backoff\")")]
    public void Mixed_case_operators_are_words(string text, string expected) => Assert.Equal(expected, Parse(text));

    // A run of filters that leads or trails a top-level OR joins the whole expression by AND. A filter inside an alternative, a run that
    // is all of its alternative and an OR inside a group keep their place; content: is a phrase, not a filter.
    [Theory]
    [InlineData("lang:go retry OR backoff", "and(lang:go, or(text(retry), text(backoff)))")]
    [InlineData("retry OR backoff lang:go", "and(or(text(retry), text(backoff)), lang:go)")]
    [InlineData("lang:go -file:test retry OR backoff NOT kind:class",
        "and(lang:go, not(file:/test/), or(text(retry), and(text(backoff), not(kind:class))))")]
    [InlineData("lang:go AND retry OR backoff", "and(lang:go, or(text(retry), text(backoff)))")]
    [InlineData("\"retry\" or \"backoff\" lang:go", "and(or(\"retry\", \"backoff\"), lang:go)")]
    [InlineData("lang:go retry OR (backoff \"jitter\")", "and(lang:go, or(text(retry), and(text(backoff), \"jitter\")))")]
    [InlineData("lang:go retry OR lang:rust", "and(lang:go, or(text(retry), lang:rust))")]
    [InlineData("retry lang:go OR backoff", "or(and(text(retry), lang:go), text(backoff))")]
    [InlineData("lang:go OR lang:rust", "or(lang:go, lang:rust)")]
    [InlineData("x AND (lang:go a OR b)", "and(text(x), or(and(lang:go, text(a)), text(b)))")]
    [InlineData("content:retry foo OR bar", "or(and(\"retry\", text(foo)), text(bar))")]
    [InlineData("case:yes count:5 retry OR backoff", "or(text(retry), text(backoff))")]
    public void Filters_around_a_top_level_or_join_the_whole_expression(string text, string expected) => Assert.Equal(expected, Parse(text));

    // kind: restricts the symbol filters of its own run, so it stays in its alternative, and so does a sym: of a run that holds a kind:.
    [Theory]
    [InlineData("retry OR (sym:Backoff) -kind:class", "or(text(retry), sym:Backoff[-class])")]
    [InlineData("retry OR sym:Backoff kind:class", "or(text(retry), sym:Backoff[class])")]
    [InlineData("retry OR backoff kind:class sym:Policy", "or(text(retry), and(text(backoff), sym:Policy[class]))")]
    [InlineData("kind:class sym:Policy retry OR backoff", "or(and(sym:Policy[class], text(retry)), text(backoff))")]
    [InlineData("lang:go retry OR backoff kind:class", "and(lang:go, or(text(retry), and(text(backoff), kind:class)))")]
    public void Kind_filters_stay_in_their_alternative(string text, string expected) => Assert.Equal(expected, Parse(text));

    // One AND may join the run of filters to the expression; a second one needs an operand.
    [Theory]
    [InlineData("repo:app AND retry OR backoff", "or(text(retry), text(backoff))")]
    [InlineData("lang:go AND retry OR backoff AND lang:rust", "and(lang:go, or(text(retry), text(backoff)), lang:rust)")]
    public void One_and_joins_the_filters_to_the_expression(string text, string expected) => Assert.Equal(expected, Parse(text));

    [Theory]
    [InlineData("repo:app AND AND retry OR backoff")] [InlineData("retry OR backoff AND AND repo:app")]
    [InlineData("lang:go AND AND retry OR backoff")] [InlineData("lang:go AND AND file:x retry OR backoff")]
    public void A_second_and_beside_the_filters_needs_an_operand(string text) =>
        Assert.Equal("A search operand is required.", Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Message);

    // - directly before a filter, a phrase, a regex or a group negates it; before a word it is part of the word.
    [Theory]
    [InlineData("retry -file:test", "and(text(retry), not(file:/test/))")]
    [InlineData("retry -lang:go -sym:^Test -content:mock", "and(text(retry), not(lang:go), not(sym:^Test), not(\"mock\"))")]
    [InlineData("retry -\"backoff policy\"", "and(text(retry), not(\"backoff policy\"))")]
    [InlineData("retry -/back.*off/", "and(text(retry), not(/back.*off/))")]
    [InlineData("retry -(backoff)", "and(text(retry), not(text(backoff)))")]
    [InlineData("retry -backoff", "text(retry -backoff)")]
    [InlineData("--force - -x", "text(--force - -x)")]
    [InlineData("retry -/api/v1", "text(retry -/api/v1)")]
    public void Minus_negates_everything_but_a_word(string text, string expected) => Assert.Equal(expected, Parse(text));

    // "…" is a phrase and /…/ a regex; content: takes a phrase or a /…/ regex, and an unquoted value is a phrase.
    [Theory]
    [InlineData("\"retry policy\"", "\"retry policy\"")]
    [InlineData("/retry\\s+policy/", "/retry\\s+policy/")]
    [InlineData("content:retry", "\"retry\"")]
    [InlineData("content:\"retry policy\"", "\"retry policy\"")]
    [InlineData("content:/a+/", "/a+/")]
    [InlineData("content:retry patterntype:regexp", "\"retry\"")]
    public void Exact_forms_are_phrases_and_regexes(string text, string expected) => Assert.Equal(expected, Parse(text));

    // case:yes sets the case mode of phrases and regexes, which are case-insensitive by default; a text node has no case mode.
    [Fact]
    public void Case_applies_to_phrases_and_regexes()
    {
        Assert.Equal<CodeQuery>([new CodeText { Text = "Policy" }, new CodeLiteral { Text = "Retry", CaseMode = CodeCaseMode.Yes },
            new CodeRegex { Pattern = "Back", CaseMode = CodeCaseMode.Yes }], Assert.IsType<AllCode>(CodeQueryParser.Parse("case:yes Policy \"Retry\" /Back/").Query).Children);
        Assert.Equal<CodeQuery>([new CodeText { Text = "Policy" }, new CodeLiteral { Text = "Retry" }, new CodeRegex { Pattern = "Back" }],
            Assert.IsType<AllCode>(CodeQueryParser.Parse("Policy \"Retry\" /Back/").Query).Children);
        Assert.Equal(CodeCaseMode.Yes, CodeQueryParser.Parse("Policy", caseMode: CodeCaseMode.Yes).CaseMode);
    }

    // patterntype:literal, keyword and standard turn each bare word into a phrase, patterntype:regexp each into a regex; phrases and
    // regexes keep their form.
    [Theory]
    [InlineData("retry backoff patterntype:keyword", "and(\"retry\", \"backoff\")")]
    [InlineData("retry backoff patterntype:literal", "and(\"retry\", \"backoff\")")]
    [InlineData("patterntype:standard retry (backoff jitter)", "and(\"retry\", \"backoff\", \"jitter\")")]
    [InlineData("retry NOT backoff patterntype:literal", "and(\"retry\", not(\"backoff\"))")]
    [InlineData("retry backoff patterntype:regexp", "and(/retry/, /backoff/)")]
    [InlineData("patterntype:regexp a.b \"c d\" NOT e lang:go", "and(/a.b/, \"c d\", not(/e/), lang:go)")]
    [InlineData("patterntype:regexp ^retry$", "/^retry$/")]
    public void Pattern_types_turn_bare_words_into_phrases_or_regexes(string text, string expected) => Assert.Equal(expected, Parse(text));

    // The pattern and result types turn each bare token into one leaf, a token that holds a space (a regex word whose slash never
    // closes, with a space in a character class) included.
    [Theory]
    [InlineData("/foo[ ]bar", "text(/foo[ ]bar)")]
    [InlineData("retry /foo[ ]bar patterntype:regexp", "and(/retry/, //foo[ ]bar/)")]
    [InlineData("/foo[ ]bar patterntype:keyword", "\"/foo[ ]bar\"")]
    [InlineData("type:path /foo[ ]bar retry", "and(file:\"/foo[ ]bar\", file:\"retry\")")]
    [InlineData("type:repo NOT /foo[ ]bar retry", "and(not(\"/foo[ ]bar\"), \"retry\")")]
    public void Pattern_types_rewrite_each_bare_token(string text, string expected) => Assert.Equal(expected, Parse(text));

    // "…" is the only phrase delimiter: single quotes are part of words, with or without a - before them.
    [Theory]
    [InlineData("'foo bar'", "text('foo bar')")]
    [InlineData("retry -'backoff'", "text(retry -'backoff')")]
    [InlineData("('retry policy') x", "text('retry policy' x)")]
    [InlineData("'it\\'s' \"a b\"", "and(text('it\\'s'), \"a b\")")]
    public void Single_quotes_are_part_of_words(string text, string expected) => Assert.Equal(expected, Parse(text));

    // Scope filters and their unions, count: and timeout: are taken out of the tree; a query of scope filters alone is the match-all node.
    [Fact]
    public void Scope_filters_and_options_are_taken_out_of_the_tree()
    {
        var parsed = CodeQueryParser.Parse("retry repo:acme count:5 (org:a or org:b) timeout:2s -repo:acme/tests");
        Assert.Equal("text(retry)", Render(parsed.Query));
        Assert.Equal(3, parsed.Scope.Count);
        Assert.Equal((5, TimeSpan.FromSeconds(2)), (parsed.Options.Count, parsed.Options.Timeout));
        foreach (var text in new[] { "repo:acme", "repo:acme -repo:acme/tests count:5", "(repo:a or repo:b)", "repo:a or repo:b", "NOT org:x" })
            Assert.IsType<MatchAllCode>(CodeQueryParser.Parse(text).Query);
    }

    // type:path returns file names: its words and phrases are path literals, or path regexes under patterntype:regexp, and its regexes
    // path regexes, so its tree has no text node. select:repo returns repositories of the file search.
    [Theory]
    [InlineData("type:path client \"a b\" /Test.*/", "and(file:\"client\", file:\"a b\", file:/Test.*/)")]
    [InlineData("type:path retry backoff", "and(file:\"retry\", file:\"backoff\")")]
    [InlineData("type:path client \"a b\" patterntype:regexp", "and(file:/client/, file:/a b/)")]
    [InlineData("type:path retry NOT test", "and(file:\"retry\", not(file:\"test\"))")]
    public void Path_results_have_path_leaves(string text, string expected)
    {
        var parsed = CodeQueryParser.Parse(text);
        Assert.Equal((CodeResultType.Path, expected), (parsed.ResultType, Render(parsed.Query)));
    }

    [Fact]
    public void Select_repo_keeps_the_file_tree()
    {
        var parsed = CodeQueryParser.Parse("retry backoff select:repo");
        Assert.Equal((true, CodeResultType.File, "text(retry backoff)"), (parsed.SelectRepository, parsed.ResultType, Render(parsed.Query)));
    }

    // type:repo matches words and phrases against repository names as literals, and type:symbol looks up the words as one name.
    [Fact]
    public void Repository_and_symbol_results_read_words_as_before()
    {
        var repository = CodeQueryParser.Parse("type:repo corfedo search");
        Assert.Equal((CodeResultType.Repository, "and(\"corfedo\", \"search\")"), (repository.ResultType, Render(repository.Query)));
        Assert.Equal("/corfedo/", Render(CodeQueryParser.Parse("type:repo corfedo patterntype:regexp").Query));
        var symbol = CodeQueryParser.Parse("discount_policy cache type:symbol");
        Assert.Equal((CodeResultType.Symbol, "discount policy cache"), (symbol.ResultType, symbol.Symbol!.Name));
        Assert.Equal(SymbolNameMatch.Contains, CodeQueryParser.Parse("Search type:symbol").Symbol!.Match);
    }

    // The parser passes words on as written: it does not clean them, drop filler, stem or classify.
    [Theory]
    [InlineData("the retry's handling() of HTTP-errors?")] [InlineData("how do I configure retries")] [InlineData("client.call() Foo::Bar")]
    [InlineData("C:\\Users regex:a symbol:Read foo:")]
    public void Words_are_passed_on_as_written(string text) => Assert.Equal($"text({text})", Parse(text));

    [Theory]
    [InlineData("retry NOT -file:test", "A clause can be negated only once.")]
    [InlineData("retry NOT -\"backoff\"", "A clause can be negated only once.")]
    [InlineData("retry not -file:test", "A clause can be negated only once.")]
    [InlineData("retry -(repo:a or repo:b)", "not cannot negate a union of scope filters; exclude each instead: -repo:a -repo:b.")]
    [InlineData("retry OR", "A search operand is required.")] [InlineData("OR retry", "A search operand is required.")]
    [InlineData("retry AND", "A search operand is required.")] [InlineData("retry NOT", "not requires a search operand.")]
    [InlineData("retry NOT NOT backoff", "not requires a search operand.")] [InlineData("retry ()", "A search operand is required.")]
    [InlineData("retry (case:yes)", "Case, type, pattern type and select options apply to the whole query; use them outside parentheses, without negation.")]
    public void Malformed_queries_are_rejected(string text, string message) =>
        Assert.Equal(message, Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Message);

    private static string Parse(string text) => Render(CodeQueryParser.Parse(text).Query);

    internal static string Render(CodeQuery query) => query switch
    {
        MatchAllCode => "*",
        CodeText text => $"text({text.Text})",
        CodeLiteral { Field: CodeQueryField.Content } literal => $"\"{literal.Text}\"",
        CodeLiteral { Field: CodeQueryField.Path } literal => $"file:\"{literal.Text}\"",
        CodeRegex { Field: CodeQueryField.Content } regex => $"/{regex.Pattern}/",
        CodeRegex { Field: CodeQueryField.Path } regex => $"file:/{regex.Pattern}/",
        CodeRegex { Field: CodeQueryField.SymbolName } regex => "sym:" + regex.Pattern,
        CodeFilter { Filter: CodeFilterKind.Language } language => "lang:" + language.Text,
        CodeFilter { Filter: CodeFilterKind.SymbolKind } kind => "kind:" + Kind(kind.SymbolKind!.Value),
        CodeFilter { Filter: CodeFilterKind.SymbolRegex } symbol =>
            $"sym:{symbol.Text}[{string.Join(",", (symbol.SymbolKinds ?? []).Select(Kind).Concat((symbol.ExcludedSymbolKinds ?? []).Select(x => "-" + Kind(x))))}]",
        AllCode all => $"and({string.Join(", ", all.Children.Select(Render))})",
        AnyCode any => $"or({string.Join(", ", any.Children.Select(Render))})",
        NotCode not => $"not({Render(not.Inner)})",
        _ => throw new InvalidOperationException(query.ToString())
    };
    private static string Kind(CodeSymbolKind kind) => kind.ToString().ToLowerInvariant();
}
