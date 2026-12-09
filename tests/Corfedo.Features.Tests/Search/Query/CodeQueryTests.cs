using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Tests.Search.Query;

[Trait("Category", "Unit")]
public sealed class CodeQueryTests
{
    // Quoting preserves spaces, colons and operator words as one literal, with Sourcegraph's escapes: \" and \\ are decoded, \n, \r
    // and \t become control characters, and any other backslash stays literal.
    [Theory]
    [InlineData("\"https://example/a:b\"", "https://example/a:b")]
    [InlineData("\"and\"", "and")] [InlineData("\"NOT\"", "NOT")] [InlineData("\"a phrase\"", "a phrase")]
    [InlineData("\"a\\\"b\"", "a\"b")] [InlineData("\"/a/\"", "/a/")] [InlineData("\"-term\"", "-term")]
    [InlineData("\"eng\\Versions.props\"", "eng\\Versions.props")] [InlineData("\"eng\\\\Versions.props\"", "eng\\Versions.props")]
    [InlineData("\"a\\nb\\tc\\rd\"", "a\nb\tc\rd")] [InlineData("\"\\u0020\\.\\b\\v\"", "\\u0020\\.\\b\\v")]
    public void Quoted_literals_preserve_their_text(string input, string expected)
    {
        var query = CodeQueryMapping.Map(CodeQueryParser.Parse(input).Query);
        Assert.Equal(expected, query.Literal.Text); Assert.Equal(CaseMode.No, query.Literal.CaseMode);
    }

    // A quoted filter value decodes the same escapes, an unknown escape in it is an error naming the filter, and a quoted
    // operand must end at its closing quote.
    [Fact]
    public void Quoted_filter_values_reject_unknown_escapes()
    {
        var hoisted = Assert.IsType<AllCode>(CodeQueryParser.Parse("\"MoqVersion\" OR \"eng\\Versions.props\" OR \"eng/Versions.props\" file:(\\.props|\\.targets)$").Query);
        var any = Assert.IsType<AnyCode>(hoisted.Children[0]);
        Assert.Equal(new CodeLiteral { Text = "eng\\Versions.props" }, any.Children[1]);
        Assert.Equal(new CodeLiteral { Text = "a\"b\\c" }, CodeQueryParser.Parse("content:\"a\\\"b\\\\c\"").Query);
        foreach (var text in new[] { "needle file:\"a\\.b\"", "content:\"eng\\Versions.props\"" })
        {
            var error = Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text));
            Assert.Equal(FailureCode.InvalidArgument, error.Code); Assert.Contains(": value has the unknown escape \\", error.Message);
        }
        Assert.Contains("file:", Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("where file:\"a\\.b\" is")).Message);
        // A quoted value ends at its closing quote, so the word after it is a bare word of the run.
        var adjacent = Assert.IsType<AllCode>(CodeQueryParser.Parse("where file:\"a\"b is").Query);
        Assert.Equal([new CodeText { Text = "where b is" }, new CodeRegex { Pattern = "a", Field = CodeQueryField.Path }],
            adjacent.Children.OrderBy(x => x is CodeText ? 0 : 1));
    }

    // A word is a regex only when it starts and ends with an unescaped slash with at least one character between; \/ is a slash.
    [Theory]
    [InlineData("/", null)] [InlineData("//", null)] [InlineData("/a/", "a")] [InlineData("/a\\/b/", "a/b")]
    [InlineData("/a\\/", null)] [InlineData("/a\\.b/", "a\\.b")] [InlineData("/api/v1/search", null)] [InlineData("/(a|b)/", "(a|b)")]
    public void Slash_delimited_words_are_regexes(string input, string? pattern)
    {
        var query = CodeQueryParser.Parse(input).Query;
        if (pattern is null) Assert.Equal(input, Assert.IsType<CodeText>(query).Text);
        else Assert.Equal(pattern, Assert.IsType<CodeRegex>(query).Pattern);
    }

    // A regex runs to the slash followed by whitespace, a closing parenthesis or the end, spaces and quotes included; a slash
    // inside a character class or elsewhere in the word does not end it.
    [Theory]
    [InlineData("/fn spawn_blocking/", "fn spawn_blocking")] [InlineData("/fn \\w+_blocking/", "fn \\w+_blocking")]
    [InlineData("/raise\\s+ValueError\\(f\"/", "raise\\s+ValueError\\(f\"")]
    [InlineData("/errors\\.New\\(\"[^\"]+\"\\)/", "errors\\.New\\(\"[^\"]+\"\\)")]
    [InlineData("/version\\s*=\\s*\"\\d+\\.\\d+\\.\\d+\"/", "version\\s*=\\s*\"\\d+\\.\\d+\\.\\d+\"")]
    [InlineData("/self\\.stop =|self\\.step =/", "self\\.stop =|self\\.step =")] [InlineData("/[^/ ]+\\.rs/", "[^/ ]+\\.rs")]
    [InlineData("/a/b/", "a/b")] [InlineData("/[/", "[")] [InlineData("/foo[0-9/", "foo[0-9")]
    public void Slash_regexes_include_spaces_and_quotes(string input, string pattern) =>
        Assert.Equal(pattern, Assert.IsType<CodeRegex>(CodeQueryParser.Parse(input).Query).Pattern);

    [Fact]
    public void Slash_regexes_end_before_the_next_operand()
    {
        var axios = Assert.IsType<AllCode>(CodeQueryParser.Parse("/\"axios\"\\s*:\\s*\"[^\"]*\"/ file:(^|/)package\\.json$").Query);
        Assert.Equal(new CodeRegex { Pattern = "\"axios\"\\s*:\\s*\"[^\"]*\"" }, axios.Children[0]);
        Assert.Equal(new CodeRegex { Pattern = "(^|/)package\\.json$", Field = CodeQueryField.Path }, axios.Children[1]);
        var group = Assert.IsType<AnyCode>(CodeQueryParser.Parse("(/a b/ OR c)").Query);
        Assert.Equal(new CodeRegex { Pattern = "a b" }, group.Children[0]);
        Assert.Equal(new CodeRegex { Pattern = "a \"b" }, CodeQueryParser.Parse("content:/a \"b/").Query);
        Assert.Equal("/fn spawn_blocking", Assert.IsType<CodeText>(CodeQueryParser.Parse("/fn spawn_blocking").Query).Text);
    }

    // Every filter of the table parses with each alias; aliases are interchangeable.
    [Fact]
    public void Every_filter_and_alias_is_recognized()
    {
        foreach (var filter in CodeQuerySyntax.Filters)
            foreach (var name in filter.Aliases.Prepend(filter.Name))
            {
                var value = filter.Name switch
                {
                    "language" => "csharp", "kind" => "method", "case" => "yes", "type" => "file", "patterntype" => "regexp", "select" => "repo",
                    "depends_on" => "npm/react", "archived" or "fork" => "only", "visibility" => "public", "count" => "10", "timeout" => "5s", _ => "value"
                };
                var parsed = CodeQueryParser.Parse($"needle {name}:{value}");
                Assert.Equal(filter.Role == CodeQueryFilterRole.Scope ? 1 : 0, parsed.Scope.Count);
                if (filter.Negatable) CodeQueryParser.Parse($"needle -{name}:{value}");
                else Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse($"needle -{name}:{value}"));
            }
        Assert.Equal(CodeQueryMapping.Map(CodeQueryParser.Parse("f:src c:retry l:go").Query), CodeQueryMapping.Map(CodeQueryParser.Parse("file:src content:retry language:go").Query));
        Assert.Equal(CodeQueryParser.Parse("r:a needle").Scope, CodeQueryParser.Parse("repo:a needle").Scope);
    }

    // file:, sym: and content: values map to path, symbol-name and content nodes with the query's case.
    [Fact]
    public void Node_filters_map_to_engine_fields_with_the_query_case()
    {
        var query = CodeQueryMapping.Map(CodeQueryParser.Parse("case:yes content:/a+/ file:\\.go$ sym:get[A-Z]\\w+ kind:method lang:C# -sym:x").Query);
        Assert.Equal((QueryField.Content, CaseMode.Yes), (query.AndNode.Children[0].Regex.Field, query.AndNode.Children[0].Regex.CaseMode));
        Assert.Equal((QueryField.Path, CaseMode.Yes, "\\.go$"), (query.AndNode.Children[1].Regex.Field, query.AndNode.Children[1].Regex.CaseMode, query.AndNode.Children[1].Regex.Pattern));
        Assert.Equal((CaseMode.Yes, SymbolKind.Method), (query.AndNode.Children[2].Filter.Symbol.Name.Regex.CaseMode, query.AndNode.Children[2].Filter.Symbol.Kinds.Single()));
        Assert.Equal("csharp", query.AndNode.Children[3].Filter.Language);
        Assert.Equal((QueryField.SymbolName, CaseMode.Yes), (query.AndNode.Children[4].NotNode.Inner.Literal.Field, query.AndNode.Children[4].NotNode.Inner.Literal.CaseMode));
    }

    // kind: describes every sym: of its AND group and nested groups outside not, never one in another or alternative; a positive
    // kind: stays a file filter for alternatives without a sym:, and a kind: without a sym: in its scope is one. -sym: keeps
    // meaning that the file has no such symbol.
    [Theory]
    [InlineData("kind:enum route", "and(kind:enum, text(route))")]
    [InlineData("kind:enum sym:route", "sym:route[enum]")]
    [InlineData("kind:enum sym:^Route", "sym:^Route[enum]")]
    [InlineData("kind:enum sym:route handler", "and(sym:route[enum], text(handler))")]
    [InlineData("lang:rust kind:enum sym:route", "and(lang:rust, sym:route[enum])")]
    [InlineData("kind:enum sym:route sym:http", "and(sym:route[enum], sym:http[enum])")]
    [InlineData("kind:enum (sym:route or sym:path)", "or(sym:route[enum], sym:path[enum])")]
    [InlineData("kind:enum (sym:route OR path)", "and(kind:enum, or(sym:route[enum], text(path)))")]
    [InlineData("kind:enum (sym:a OR x) (sym:b OR y)", "and(kind:enum, or(sym:a[enum], text(x)), or(sym:b[enum], text(y)))")]
    [InlineData("kind:enum (x OR (lang:go sym:a))", "and(kind:enum, or(text(x), and(lang:go, sym:a[enum])))")]
    [InlineData("(kind:enum or kind:class) (sym:route OR path)", "and(or(kind:enum, kind:class), or(sym:route[enum,class], text(path)))")]
    [InlineData("kind:enum sym:a -sym:t", "and(sym:a[enum], not(sym:t))")]
    [InlineData("kind:enum x -sym:t", "and(kind:enum, text(x), not(sym:t))")]
    [InlineData("(kind:enum or lang:rust) sym:x", "and(or(kind:enum, lang:rust), sym:x)")]
    [InlineData("-kind:enum sym:b (sym:a OR x)", "and(sym:b[-enum], or(sym:a[-enum], text(x)))")]
    [InlineData("kind:enum sym:route (sym:path OR b)", "and(sym:route[enum], or(sym:path[enum], text(b)))")]
    [InlineData("(kind:enum sym:route) or (kind:class sym:router)", "or(sym:route[enum], sym:router[class])")]
    [InlineData("kind:enum sym:route or lang:go", "or(sym:route[enum], lang:go)")]
    [InlineData("(kind:enum or kind:class) sym:route", "sym:route[enum,class]")]
    [InlineData("-kind:enum sym:route", "sym:route[-enum]")]
    [InlineData("not kind:enum sym:route", "sym:route[-enum]")]
    [InlineData("kind:enum (-kind:class sym:route)", "sym:route[enum,-class]")]
    [InlineData("kind:enum -sym:test", "and(kind:enum, not(sym:test))")]
    [InlineData("not (kind:enum sym:test) a", "and(not(sym:test[enum]), text(a))")]
    [InlineData("kind:enum kind:class", "and(kind:enum, kind:class)")]
    [InlineData("kind:enum or sym:route", "or(kind:enum, sym:route)")]
    [InlineData("type:path kind:enum sym:route", "sym:route[enum]")]
    public void Kind_filters_bind_to_symbol_filters_of_their_group(string text, string expected) =>
        Assert.Equal(expected, Render(CodeQueryMapping.Map(CodeQueryParser.Parse(text).Query)));

    // A symbol has one kind, so a sym: cannot take two kind: terms; an or group of kinds names several.
    [Theory]
    [InlineData("kind:enum kind:class sym:route")] [InlineData("kind:enum (kind:class sym:route)")]
    [InlineData("kind:enum (x OR (kind:class sym:b))")]
    public void Several_kinds_for_one_symbol_are_rejected(string text) =>
        Assert.Contains("(kind:enum or kind:class) sym:route", Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Message);

    // A -kind: describes the sym: terms of its group, so an alternative of the group without a sym: has nothing it could describe.
    [Theory]
    [InlineData("-kind:enum (sym:a OR x)")] [InlineData("-kind:class (kind:enum (sym:a OR x))")]
    [InlineData("word (kind:enum or sym:Read) -kind:constant")]
    public void Negative_kinds_beside_alternatives_without_a_symbol_are_rejected(string text) =>
        Assert.Contains("(-kind:enum sym:route) or path", Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Message);

    private static string Render(SearchAst node) => node.NodeCase switch
    {
        SearchAst.NodeOneofCase.AndNode => $"and({string.Join(", ", node.AndNode.Children.Select(Render))})",
        SearchAst.NodeOneofCase.OrNode => $"or({string.Join(", ", node.OrNode.Children.Select(Render))})",
        SearchAst.NodeOneofCase.NotNode => $"not({Render(node.NotNode.Inner)})",
        SearchAst.NodeOneofCase.Text => $"text({node.Text.Text})",
        SearchAst.NodeOneofCase.Literal => (node.Literal.Field == QueryField.SymbolName ? "sym:" : "") + node.Literal.Text,
        SearchAst.NodeOneofCase.Regex => (node.Regex.Field == QueryField.SymbolName ? "sym:" : "") + node.Regex.Pattern,
        _ => node.Filter.KindCase switch
        {
            FilterNode.KindOneofCase.SymbolKind => "kind:" + Kind(node.Filter.SymbolKind),
            FilterNode.KindOneofCase.Language => "lang:" + node.Filter.Language,
            FilterNode.KindOneofCase.Symbol => $"sym:{node.Filter.Symbol.Name.Contains?.Text ?? node.Filter.Symbol.Name.Regex.Text}" +
                $"[{string.Join(",", node.Filter.Symbol.Kinds.Select(Kind).Concat(node.Filter.Symbol.ExcludedKinds.Select(x => "-" + Kind(x))))}]",
            _ => throw new InvalidOperationException(node.ToString())
        }
    };
    private static string Kind(SymbolKind kind) => kind.ToString().ToLowerInvariant();

    // Sourcegraph documentation examples parse with Sourcegraph's meaning.
    [Theory]
    [InlineData("needle file:\\.go$", "\\.go$")] [InlineData("needle file:config\\.(json|yaml)$", "config\\.(json|yaml)$")]
    [InlineData("needle file:^Dockerfile$", "^Dockerfile$")]
    public void Documented_file_examples_are_path_regexes(string text, string pattern)
    {
        var path = Assert.IsType<CodeRegex>(Assert.IsType<AllCode>(CodeQueryParser.Parse(text).Query).Children[1]);
        Assert.Equal((CodeQueryField.Path, pattern), (path.Field, path.Pattern));
    }

    [Theory]
    [InlineData("sym:^execute", "^execute")] [InlineData("sym:get[A-Z]\\w+", "get[A-Z]\\w+")]
    public void Documented_symbol_examples_are_symbol_name_regexes(string text, string pattern)
    {
        var symbol = Assert.IsType<CodeRegex>(CodeQueryParser.Parse(text).Query);
        Assert.Equal((CodeQueryField.SymbolName, pattern), (symbol.Field, symbol.Pattern));
    }

    // type:symbol takes one word or /…/ pattern, several words or one phrase, with optional kind:, lang: and one file:; other forms
    // are rejected.
    [Fact]
    public void Symbol_type_maps_to_one_lookup_matcher()
    {
        var literal = CodeQueryParser.Parse("Search type:symbol kind:method file:^src/ lang:c# repo:corfedo").Symbol!;
        Assert.Equal(("Search", SymbolNameMatch.Contains, false, CodeSymbolKind.Method, "^src/", "csharp", (IReadOnlyList<string>?)null),
            (literal.Name, literal.Match, literal.CaseSensitive, literal.Kind, literal.PathRegex, literal.Language, literal.Words));
        var regex = CodeQueryParser.Parse("/^Get.*Async$/ type:symbol case:yes").Symbol!;
        Assert.Equal(("^Get.*Async$", SymbolNameMatch.Regex, true), (regex.Name, regex.Match, regex.CaseSensitive));
        var words = CodeQueryParser.Parse("discount_policy cache type:symbol").Symbol!;
        Assert.Equal(["discount", "policy", "cache"], words.Words!); Assert.False(words.Phrase);
        var phrase = CodeQueryParser.Parse("type:symbol \"retry policy\" kind:class").Symbol!;
        Assert.Equal(["retry", "policy"], phrase.Words!); Assert.True(phrase.Phrase); Assert.Equal(CodeSymbolKind.Class, phrase.Kind);
        Assert.Equal(["a", "or", "b"], CodeQueryParser.Parse("a or b type:symbol").Symbol!.Words!);
        foreach (var text in new[] { "type:symbol", "a OR b type:symbol", "a NOT b type:symbol", "a -file:x type:symbol", "a -lang:go type:symbol",
            "a sym:x type:symbol", "content:a type:symbol", "a file:x file:y type:symbol", "a lang:go lang:rust type:symbol", "a /b/ type:symbol",
            "\"a b\" c type:symbol", "a b case:yes type:symbol", ":: -- type:symbol", string.Join(' ', Enumerable.Range(0, 17).Select(x => $"w{x}")) + " type:symbol" })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Code);
    }

    // Filter names of two or more letters match in any letter case; one-letter aliases only in lowercase.
    [Fact]
    public void Filter_names_match_in_any_case_except_one_letter_aliases()
    {
        Assert.Equal(CodeQueryMapping.Map(CodeQueryParser.Parse("x lang:go file:a").Query), CodeQueryMapping.Map(CodeQueryParser.Parse("x Lang:go FILE:a").Query));
        Assert.Equal(CodeResultType.Path, CodeQueryParser.Parse("x Type:path").ResultType);
        Assert.Equal("C:\\Users", Assert.IsType<CodeText>(CodeQueryParser.Parse("C:\\Users").Query).Text);
        Assert.Contains("rev:", Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("x REV:main")).Message);
    }

    // path: is Sourcegraph's alias of file:.
    [Fact]
    public void Path_is_an_alias_of_file() =>
        Assert.Equal(CodeQueryMapping.Map(CodeQueryParser.Parse("retry file:^src/").Query), CodeQueryMapping.Map(CodeQueryParser.Parse("retry path:^src/").Query));

    // A scope filter in a group that is not a union of scopes names the rewrite that applies, and a type:symbol name given twice the sym:
    // rewrite; an unsupported type:symbol shape names what Symbols search does not support.
    [Theory]
    [InlineData("(repo:a foo) or (repo:b bar)", "run one search for each scope")]
    [InlineData("x not (repo:a or org:b)", "-repo:a -org:b")] [InlineData("x NOT (repo:a or repo:b)", "-repo:a -repo:b")]
    [InlineData("x (repo:a or -repo:b)", "(repo:a or repo:b) -repo:c")] [InlineData("x (repo:a or (repo:b org:c))", "cannot be nested")]
    [InlineData("x repo:a or repo:b", "(repo:a or org:b)")]
    [InlineData("a sym:x type:symbol", "write sym:x type:symbol")]
    [InlineData("a OR b type:symbol", "doesn't support or, not")]
    public void Unsupported_shapes_name_their_rewrite(string text, string rewrite) =>
        Assert.Contains(rewrite, Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Message);

    // select:symbol is Sourcegraph's type:symbol and select:symbol.<kind> its type:symbol kind:<kind>, with or beside type:symbol.
    [Theory]
    [InlineData("zoektSearch select:symbol", "zoektSearch type:symbol")]
    [InlineData("type:symbol zoektSearch select:symbol.function", "type:symbol zoektSearch kind:function")]
    [InlineData("select:symbol.constructor sym:^New", "type:symbol kind:constructor sym:^New")]
    [InlineData("select:symbol.property kind:property Name", "type:symbol kind:property Name")]
    public void Select_symbol_is_type_symbol(string select, string type) =>
        Assert.Equal(CodeQueryParser.Parse(type).Symbol, CodeQueryParser.Parse(select).Symbol);

    // kind: and select:symbol. take declaration kinds: an impl block declares nothing, and Sourcegraph's field and enum-member kinds name
    // the kinds Corfedo stores them as.
    [Theory]
    [InlineData("type:file x select:symbol", "takes type:symbol or no type:")]
    [InlineData("kind:class x select:symbol.enum", "select:symbol.enum and kind:class name different kinds")]
    [InlineData("select:symbol.impl x", "An impl block declares nothing")]
    [InlineData("kind:impl x", "An impl block declares nothing")]
    [InlineData("select:symbol.field x", "use kind:variable or kind:constant")]
    [InlineData("kind:enum-member x", "use kind:constant")]
    [InlineData("kind:namespace x", "use one of function, method, class, interface, struct, enum, variable, constant, type, module, trait, macro, " +
        "resource, constructor, property.")]
    [InlineData("select:symbols x", "only select:repo, select:symbol and select:symbol.<kind> are")]
    [InlineData("select:symbol. x", "Unknown symbol kind")]
    public void Symbol_kinds_are_declaration_kinds(string text, string message) =>
        Assert.Contains(message, Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Message);

    [Fact]
    public void A_result_type_argument_other_than_symbol_conflicts_with_select_symbol() =>
        Assert.Equal("Conflicting search result options.",
            Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("x select:symbol", resultType: CodeResultType.File)).Message);

    // With type:symbol one sym: regex is the symbol name, with its kind, language, path and scope filters.
    [Fact]
    public void A_sym_regex_names_the_symbol_of_type_symbol()
    {
        var parsed = CodeQueryParser.Parse("sym:Runtime kind:struct repo:tokio lang:rust file:^src/ type:symbol");
        Assert.Equal(new SymbolQuery { Name = "Runtime", Match = SymbolNameMatch.Regex, CaseSensitive = false, Kind = CodeSymbolKind.Struct,
            Language = "rust", PathRegex = "^src/" }, parsed.Symbol);
        Assert.Single(parsed.Scope);
        Assert.True(CodeQueryParser.Parse("sym:^Get case:yes type:symbol").Symbol!.CaseSensitive);
        foreach (var text in new[] { "sym:a sym:b type:symbol", "sym:a /b/ type:symbol", "-sym:a type:symbol" })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Code);
    }

    // Recognized Sourcegraph filters without support are rejected by name, with the reason and how to search the text, instead of
    // searched as text.
    [Theory]
    [InlineData("rev:main")] [InlineData("revision:main")] [InlineData("branch:main")] [InlineData("b:main")] [InlineData("select:file")]
    [InlineData("author:me")] [InlineData("committer:me")] [InlineData("before:yesterday")]
    [InlineData("after:yesterday")] [InlineData("message:fix")] [InlineData("msg:fix")] [InlineData("repo:has.file(x)")]
    [InlineData("file:has.owner(x)")] [InlineData("type:diff")] [InlineData("type:commit")]
    public void Unsupported_sourcegraph_filters_are_rejected_by_name(string filter)
    {
        var error = Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("needle " + filter));
        Assert.Equal(FailureCode.InvalidArgument, error.Code); Assert.Contains(filter.Split(':')[0] + ":", error.Message);
    }
    [Fact]
    public void Unsupported_filters_say_why_and_how_to_search_the_text()
    {
        Assert.Equal("The rev: filter is not supported: Corfedo searches the one indexed revision of each repository. To search for the text, quote it: \"rev:…\".",
            Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("x rev:main")).Message);
        Assert.Contains("no commit or diff search", Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("x author:me")).Message);
    }

    // Unknown fields and punctuation are words.
    [Theory]
    [InlineData("regex:a")] [InlineData("filename:a")] [InlineData("extension:cs")] [InlineData("symbol:Read")]
    [InlineData("client.call()")] [InlineData("https://host:443/x")] [InlineData("System::Console")] [InlineData("foo:")] [InlineData("foo)")]
    public void Unknown_fields_and_punctuation_are_words(string input) =>
        Assert.Equal(input, Assert.IsType<CodeText>(CodeQueryParser.Parse(input).Query).Text);

    // Malformed syntax and unanchored negation fail with an application validation error before any engine operation.
    [Theory]
    [InlineData("")] [InlineData(" ")] [InlineData("file:")] [InlineData("c:")] [InlineData("(foo")] [InlineData("foo OR")] [InlineData("AND foo")]
    [InlineData("foo AND OR bar")] [InlineData("\"unterminated")] [InlineData("file:\"bad\\q\"")] [InlineData("\"\"")] [InlineData("NOT foo")]
    [InlineData("-file:x")] [InlineData("foo OR NOT bar")] [InlineData("NOT foo AND NOT bar")] [InlineData("foo NOT NOT bar")] [InlineData("-\"foo\"")]
    [InlineData("lang:klingon")] [InlineData("kind:Method")] [InlineData("not -file:x a")] [InlineData("not \"foo\"")]
    public void Invalid_syntax_or_unanchored_negation_is_rejected(string query) =>
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(CodeQueryParser.Parse(query).Query)).Code);

    // Whole-query options appear at most once, never negated or grouped; an omitted typed option never conflicts and an equal one is accepted.
    [Theory]
    [InlineData("case:no")] [InlineData("a case:no case:no")] [InlineData("a case:no case:yes")] [InlineData("a type:file type:file")]
    [InlineData("(a case:no)")] [InlineData("a -case:no")] [InlineData("a not type:repo")] [InlineData("a case:auto")]
    [InlineData("a type:filematch")] [InlineData("a type:filename")] [InlineData("a patterntype:regex")] [InlineData("patterntype:regexp")]
    public void Invalid_options_are_rejected(string input) =>
        Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(input));

    [Fact]
    public void Typed_options_conflict_only_when_they_differ()
    {
        Assert.Equal(CodeCaseMode.No, CodeQueryParser.Parse("Client").CaseMode);
        Assert.Equal(CodeCaseMode.Yes, Assert.IsType<CodeLiteral>(Assert.IsType<AnyCode>(CodeQueryParser.Parse("\"a\" or \"b\" case:yes").Query).Children[0]).CaseMode);
        Assert.Equal(CodeCaseMode.Yes, CodeQueryParser.Parse("Client case:yes").CaseMode);
        Assert.Equal(CodeCaseMode.Yes, Assert.IsType<CodeLiteral>(CodeQueryParser.Parse("\"Client\"", caseMode: CodeCaseMode.Yes).Query).CaseMode);
        Assert.Equal(CodeCaseMode.Yes, CodeQueryParser.Parse("Client case:yes", caseMode: CodeCaseMode.Yes).CaseMode);
        Assert.Equal(CodeResultType.Path, CodeQueryParser.Parse("Client type:path", resultType: CodeResultType.Path).ResultType);
        Assert.Equal(CodeResultType.Path, CodeQueryParser.Parse("Client", resultType: CodeResultType.Path).ResultType);
        Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("Client case:no", caseMode: CodeCaseMode.Yes));
        Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("Client type:repo", resultType: CodeResultType.Path));
    }

    // Regex values keep escaped characters, character classes and their own grouping inside the operand.
    [Theory]
    [InlineData("file:\\b[A-Z](foo|bar)\\b", "\\b[A-Z](foo|bar)\\b")]
    [InlineData("(file:a(b|c) and client)", "a(b|c)")] [InlineData("(file:a[)] and client)", "a[)]")]
    public void Regex_grouping_remains_inside_the_operand(string input, string pattern)
    {
        var query = CodeQueryParser.Parse(input).Query;
        Assert.Equal(pattern, query is AllCode all ? Assert.IsType<CodeRegex>(all.Children[0]).Pattern : Assert.IsType<CodeRegex>(query).Pattern);
    }

    // Path and symbol-name regexes become literals only where both select the same strings (G15).
    [Theory]
    [InlineData("Client", CodeCaseMode.No, true)] [InlineData("lib/Main_1-x", CodeCaseMode.No, true)] [InlineData("Kit", CodeCaseMode.Yes, true)]
    [InlineData("kit", CodeCaseMode.No, false)] [InlineData("Search", CodeCaseMode.No, false)] [InlineData("Search", CodeCaseMode.Yes, true)]
    [InlineData("Größe", CodeCaseMode.No, false)] [InlineData("Größe", CodeCaseMode.Yes, true)] [InlineData("a.b", CodeCaseMode.Yes, false)]
    [InlineData("^src", CodeCaseMode.Yes, false)] [InlineData("a\\-b", CodeCaseMode.Yes, false)] [InlineData("a{2}", CodeCaseMode.Yes, false)]
    [InlineData("a|b", CodeCaseMode.Yes, false)] [InlineData("cs$", CodeCaseMode.Yes, false)] [InlineData("a+", CodeCaseMode.Yes, false)]
    public void Literal_fast_path_applies_only_to_equivalent_values(string value, CodeCaseMode mode, bool literal)
    {
        foreach (var field in new[] { CodeQueryField.Path, CodeQueryField.SymbolName })
        {
            var node = CodeQueryMapping.Map(new CodeRegex { Pattern = value, Field = field, CaseMode = mode });
            Assert.Equal(literal ? SearchAst.NodeOneofCase.Literal : SearchAst.NodeOneofCase.Regex, node.NodeCase);
            if (literal) Assert.Equal((value, mode == CodeCaseMode.Yes ? CaseMode.Yes : CaseMode.No), (node.Literal.Text, node.Literal.CaseMode));
        }
        Assert.Equal(SearchAst.NodeOneofCase.Regex, CodeQueryMapping.Map(new CodeRegex { Pattern = value, CaseMode = mode }).NodeCase);
    }

    [Fact]
    public void Directory_filter_counts_toward_the_single_mapped_tree_limit()
    {
        var directory = new RepositoryDirectoryScope { RepositoryId = 1, Prefix = "src" };
        var children = Enumerable.Range(0, CodeReadLimits.MaximumQueryNodes - 2).Select(_ => (CodeQuery)new MatchAllCode()).ToArray();
        Assert.Equal(CodeReadLimits.MaximumQueryNodes - 1, CodeQueryMapping.Map(new AllCode { Children = children }, directory).AndNode.Children.Count);
        var full = new AllCode { Children = children.Append(new MatchAllCode()).ToArray() };
        Assert.Equal(CodeReadLimits.MaximumQueryNodes - 1, CodeQueryMapping.Map(full).AndNode.Children.Count);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(full, directory)).Code);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new NotCode { Inner = new MatchAllCode() }, directory)).Code);
    }

    // Structured regex/filter nodes preserve exact fields and symbol kinds; only symbol-name filters carry a case option.
    [Fact]
    public void Structured_regex_filters_and_bounds_use_the_same_contract()
    {
        var query = CodeQueryMapping.Map(new AllCode { Children = [new CodeRegex { Pattern = "^Read", Field = CodeQueryField.SymbolName },
            new CodeFilter { Filter = CodeFilterKind.SymbolKind, SymbolKind = CodeSymbolKind.Method },
            new CodeFilter { Filter = CodeFilterKind.SymbolExact, Text = "ReadFile", CaseMode = CodeCaseMode.Yes },
            new CodeFilter { Filter = CodeFilterKind.SymbolContains, Text = "Read" }] });
        Assert.Equal("^Read", query.AndNode.Children[0].Regex.Pattern);
        Assert.Equal(SymbolKind.Method, query.AndNode.Children[1].Filter.SymbolKind);
        Assert.Equal(CaseMode.Yes, query.AndNode.Children[2].Filter.SymbolName.ExactMatch.CaseMode);
        Assert.Equal(CaseMode.No, query.AndNode.Children[3].Filter.SymbolName.Contains.CaseMode);
        Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new AllCode { Children = Enumerable.Range(0, 1024).Select(_ => (CodeQuery)new MatchAllCode()).ToArray() }));
        Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(new string('(', 17) + "word" + new string(')', 17)));
        Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new CodeLiteral { Text = "a", Field = (CodeQueryField)999 }));
        Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new CodeFilter { Filter = CodeFilterKind.PathContains, Text = "a", CaseMode = CodeCaseMode.Yes }));
        Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new CodeFilter { Filter = CodeFilterKind.SymbolKind, SymbolKind = CodeSymbolKind.Method, CaseMode = CodeCaseMode.No }));
        Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new CodeFilter { Filter = CodeFilterKind.SymbolKind, SymbolKind = CodeSymbolKind.Impl }));
        Assert.Equal(SymbolKind.Constructor, CodeQueryMapping.Map(new CodeFilter { Filter = CodeFilterKind.SymbolKind, SymbolKind = CodeSymbolKind.Constructor }).Filter.SymbolKind);
        Assert.Equal(SymbolKind.Property, CodeQueryMapping.Map(new CodeFilter { Filter = CodeFilterKind.SymbolKind, SymbolKind = CodeSymbolKind.Property }).Filter.SymbolKind);
    }

    // Symbol kinds restrict only symbol-name filters, each a declaration kind listed once.
    [Fact]
    public void Symbol_filters_with_kinds_map_to_the_engine_symbol_filter()
    {
        var symbol = CodeQueryMapping.Map(new CodeFilter { Filter = CodeFilterKind.SymbolExact, Text = "Route", CaseMode = CodeCaseMode.Yes,
            SymbolKinds = [CodeSymbolKind.Enum, CodeSymbolKind.Class], ExcludedSymbolKinds = [CodeSymbolKind.Class] }).Filter.Symbol;
        Assert.Equal(("Route", CaseMode.Yes), (symbol.Name.ExactMatch.Text, symbol.Name.ExactMatch.CaseMode));
        Assert.Equal([SymbolKind.Enum, SymbolKind.Class], symbol.Kinds);
        Assert.Equal([SymbolKind.Class], symbol.ExcludedKinds);
        foreach (var invalid in new[]
        {
            new CodeFilter { Filter = CodeFilterKind.PathContains, Text = "a", SymbolKinds = [CodeSymbolKind.Enum] },
            new CodeFilter { Filter = CodeFilterKind.SymbolContains, Text = "a", SymbolKinds = [CodeSymbolKind.Enum, CodeSymbolKind.Enum] },
            new CodeFilter { Filter = CodeFilterKind.SymbolContains, Text = "a", ExcludedSymbolKinds = [(CodeSymbolKind)99] },
            new CodeFilter { Filter = CodeFilterKind.SymbolContains, Text = "a", SymbolKinds = [CodeSymbolKind.Impl] },
        })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(invalid)).Code);
    }

    // Language names and aliases resolve case-insensitively to engine identifiers; an unknown name lists the supported set.
    [Theory]
    [InlineData("C#", "csharp")] [InlineData("cs", "csharp")] [InlineData("CSharp", "csharp")] [InlineData("c++", "cpp")] [InlineData("cpp", "cpp")]
    [InlineData("golang", "go")] [InlineData("Go", "go")] [InlineData("ts", "typescript")] [InlineData("TypeScript", "typescript")]
    [InlineData("js", "javascript")] [InlineData("py", "python")] [InlineData("Objective-C", "objective-c")] [InlineData("\"protocol buffer\"", "protobuf")]
    [InlineData("Razor", "razor")] [InlineData("cshtml", "razor")] [InlineData("mmd", "mermaid")] [InlineData("txt", "text")]
    public void Language_aliases_resolve_to_engine_identifiers(string name, string identifier) =>
        Assert.Equal(identifier, Assert.IsType<CodeFilter>(CodeQueryParser.Parse("lang:" + name).Query).Text);

    [Fact]
    public void Unknown_language_names_the_value_and_lists_supported_identifiers()
    {
        var error = Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("lang:klingon"));
        Assert.StartsWith("Unknown language \"klingon\";", error.Message);
        Assert.All(CodeLanguages.Identifiers, x => Assert.Contains(x, error.Message));
    }

    // A query the engine does not run is an invalid argument with a message by its reason; a reason without its own message, or one
    // this version does not know, is an unsupported query.
    [Theory]
    [InlineData(QueryError.NoTerms, "The query has only short or common words, which are not searched. Put text in quotes to match it exactly, as in \"fn\".")]
    [InlineData(QueryError.InvalidRegex, "The regular expression is not valid or is too complex.")]
    [InlineData(QueryError.InvalidGlob, "A file pattern is not valid.")]
    [InlineData(QueryError.TooDeep, "The query is too long or has too many parts.")]
    [InlineData(QueryError.TooManyNodes, "The query is too long or has too many parts.")]
    [InlineData(QueryError.TooManyPatterns, "The query is too long or has too many parts.")]
    [InlineData(QueryError.TooMuchText, "The query is too long or has too many parts.")]
    [InlineData(QueryError.TooLong, "The query is too long or has too many parts.")]
    [InlineData(QueryError.TooManyTerms, "The query is too long or has too many parts.")]
    [InlineData(QueryError.Unspecified, "This query is not supported.")]
    [InlineData(QueryError.EmptyGroup, "This query is not supported.")]
    [InlineData(QueryError.UnanchoredNot, "This query is not supported.")]
    [InlineData(QueryError.EmptyLeaf, "This query is not supported.")]
    [InlineData(QueryError.UnsupportedField, "This query is not supported.")]
    [InlineData(QueryError.NameWordCount, "This query is not supported.")]
    [InlineData((QueryError)99, "This query is not supported.")]
    public void A_query_the_engine_does_not_run_has_a_message_by_its_reason(QueryError reason, string message)
    {
        var error = CodeQueryParser.NotRun(reason);
        Assert.Equal((FailureCode.InvalidArgument, message), (error.Code, error.Message));
    }
}
