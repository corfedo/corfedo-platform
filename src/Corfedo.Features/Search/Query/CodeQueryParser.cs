using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;

namespace Corfedo.Features.Search.Query;

/// <summary>
/// The search grammar, one for every search:
/// <code>
/// query  := or
/// or     := and ( OR and )*
/// and    := run ( AND run )*
/// run    := ( NOT? clause )+
/// clause := word | "phrase" | /regex/ | filter | ( or )
/// </code>
/// The clauses of a run are combined by AND. The bare words of a run that are not negated, in order and wherever they stand, are
/// one text node; a negated word, or a negated group of bare words, is its own text node under NOT, and a group of bare words that
/// is not negated is read as its words in the enclosing run. Uppercase AND, OR and NOT are operators; lowercase and and or are
/// operators between two clauses that are not bare words, lowercase not directly before such a clause, and words elsewhere. NOT
/// binds tighter than AND, AND tighter than OR. A - directly before a filter, a phrase, a regex or a group negates it; before a
/// word it is part of the word. "…" is a phrase (Sourcegraph escapes) and /…/ a regex; filters come from
/// <see cref="CodeQuerySyntax"/>. Scope filters and their unions, count: and timeout: are taken out of the tree, and the
/// whole-query options case:, type:, patterntype: and select: change it as a whole. The words are passed on as written: the engine
/// analyses them.
/// </summary>
public static class CodeQueryParser
{
    public static ParsedCodeQuery Parse(string text, CodeCaseMode? caseMode = null, CodeResultType? resultType = null)
    {
        RequireText(text);
        if (caseMode is { } casing && !Enum.IsDefined(casing) || resultType is { } projection && !Enum.IsDefined(projection))
            throw Invalid("Unknown search case or result type.");
        return new Parser(text, caseMode, resultType).Parse();
    }

    /// <summary>The parentheses that enclose a union of positive scope filters, by the index of the opening one.</summary>
    private static Dictionary<int, int> Unions(IReadOnlyList<QueryToken> tokens)
    {
        // A union holds no parenthesis, so only the last opening one before a closing one can enclose it; one pass keeps the work linear.
        var unions = new Dictionary<int, int>();
        var open = -1;
        for (var index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].Kind == QueryTokenKind.Left) open = index;
            else if (tokens[index].Kind == QueryTokenKind.Right)
            {
                if (open >= 0 && Union(tokens, open + 1, index) is not null) unions[open] = index;
                open = -1;
            }
        }
        return unions;
    }

    /// <summary>The tokens of the alternatives when the tokens from start to end are a or b or … of positive scope filters, or null.</summary>
    private static IReadOnlyList<int>? Union(IReadOnlyList<QueryToken> tokens, int start, int end)
    {
        if (end - start < 3 || (end - start) % 2 == 0) return null;
        var alternatives = new List<int>();
        for (var index = start; index < end; index++)
        {
            var token = tokens[index];
            if ((index - start) % 2 == 1 ? token.Kind != QueryTokenKind.Or
                : token is not { Kind: QueryTokenKind.Filter, Negated: false, Filter.Role: CodeQueryFilterRole.Scope } || token.Depth != tokens[start].Depth)
                return null;
            if ((index - start) % 2 == 0) alternatives.Add(index);
        }
        return alternatives;
    }

    /// <summary>
    /// Filters around OR: a run of filters that leads the first alternative of a top-level OR, or trails its last, joins the whole
    /// expression by AND, so lang:go retry OR backoff is lang:go AND (retry OR backoff). The run holds filters of any kind but
    /// content:, which is a phrase or a regex, and kind:, which restricts the symbol filters of its own run, and unions of scope
    /// filters, each possibly after NOT and joined side by side or by one AND. A run that is all of its alternative stays in it, so
    /// lang:go OR lang:rust is an OR of the two, and so does a run with a sym: beside a kind: of its alternative. Returns where the
    /// leading run ends, the expression between the runs starts and ends, and the trailing run starts; null when no run joins.
    /// </summary>
    private static (int Lead, int Start, int End, int Trail)? Hoist(IReadOnlyList<QueryToken> tokens, Dictionary<int, int> unions)
    {
        var closing = unions.ToDictionary(x => x.Value, x => x.Key);
        int lead = 0, index = 0;
        while (index < tokens.Count)
        {
            if (tokens[index].Kind == QueryTokenKind.And)
            {
                if (index > 0 && tokens[index - 1].Kind == QueryTokenKind.And) break;
                index++;
                continue;
            }
            var width = Leading(index);
            if (width == 0) break;
            lead = index += width;
        }
        var start = lead < tokens.Count && tokens[lead].Kind == QueryTokenKind.And ? lead + 1 : lead;
        if (start == tokens.Count || tokens[start].Kind is QueryTokenKind.Or or QueryTokenKind.Right or QueryTokenKind.And
            || Kind(index) && Symbols(0, lead)) lead = start = 0;
        int trail = tokens.Count;
        index = tokens.Count;
        while (index > start)
        {
            if (tokens[index - 1].Kind == QueryTokenKind.And)
            {
                if (index < tokens.Count && tokens[index].Kind == QueryTokenKind.And) break;
                index--;
                continue;
            }
            var width = Trailing(index - 1);
            if (width == 0 || index - width < start) break;
            trail = index -= width;
        }
        var end = trail > start && tokens[trail - 1].Kind == QueryTokenKind.And ? trail - 1 : trail;
        if (end == start || tokens[end - 1].Kind is QueryTokenKind.Or or QueryTokenKind.Not or QueryTokenKind.Left or QueryTokenKind.And
            || index > start && Kind(index - 1) && Symbols(trail, tokens.Count)) end = trail = tokens.Count;
        if (lead == 0 && trail == tokens.Count) return null;
        for (index = start; index < end; index++)
            if (tokens[index] is { Kind: QueryTokenKind.Or, Depth: 0 }) return (lead, start, end, trail);
        return null;

        // The number of tokens of the filter or union starting at the index, NOT included; 0 for any other clause.
        int Leading(int index)
        {
            var at = tokens[index].Kind == QueryTokenKind.Not ? index + 1 : index;
            if (at == tokens.Count) return 0;
            if (Filter(at)) return at - index + 1;
            return unions.TryGetValue(at, out var close) ? close - index + 1 : 0;
        }
        // The number of tokens of the filter or union ending at the index, a NOT before it included; 0 for any other clause.
        int Trailing(int index)
        {
            var first = Filter(index) ? index : closing.TryGetValue(index, out var open) ? open : -1;
            if (first < 0) return 0;
            if (first > 0 && tokens[first - 1].Kind == QueryTokenKind.Not) first--;
            return index - first + 1;
        }
        bool Filter(int index) => tokens[index] is { Kind: QueryTokenKind.Filter, Filter.Name: not ("content" or "kind") };
        // Whether a kind: filter, possibly after NOT, stands at the index (or ends there).
        bool Kind(int index) => index >= 0 && index < tokens.Count && (tokens[index] is { Kind: QueryTokenKind.Filter, Filter.Name: "kind" }
            || tokens[index].Kind == QueryTokenKind.Not && index + 1 < tokens.Count && tokens[index + 1] is { Kind: QueryTokenKind.Filter, Filter.Name: "kind" });
        bool Symbols(int from, int to) => tokens.Skip(from).Take(to - from).Any(x => x is { Kind: QueryTokenKind.Filter, Filter.Name: "sym" });
    }

    /// <summary>
    /// Reads and, or and not as the grammar does: uppercase AND, OR and NOT are operators; lowercase and and or are operators
    /// between two clauses that are not bare words, lowercase not directly before such a clause; every other spelling and position is
    /// a word. A clause that is not a bare word is a phrase, a regex, a filter, a group or a union, possibly negated with - or NOT.
    /// </summary>
    private static QueryToken[] Operators(IReadOnlyList<QueryToken> tokens)
    {
        var result = tokens.ToArray();
        for (var index = 0; index < result.Length; index++)
        {
            var token = result[index];
            if (token.Kind is not (QueryTokenKind.And or QueryTokenKind.Or or QueryTokenKind.Not) || token.Text is "AND" or "OR" or "NOT") continue;
            if (token.Text is not ("and" or "or" or "not") || !Starts(index + 1) || token.Kind != QueryTokenKind.Not && (index == 0 || !Ends(result[index - 1])))
                result[index] = token with { Kind = QueryTokenKind.Term };
        }
        return result;

        // Whether a clause that is not a bare word starts at the index, after any NOT or not before it; such a not is an operator.
        bool Starts(int index)
        {
            while (index < tokens.Count && tokens[index] is { Kind: QueryTokenKind.Not, Text: "NOT" or "not" }) index++;
            return index < tokens.Count && (tokens[index].Kind is QueryTokenKind.Left or QueryTokenKind.Filter || Exact(tokens[index]));
        }
        static bool Ends(QueryToken token) => token.Kind is QueryTokenKind.Right or QueryTokenKind.Filter || Exact(token);
        static bool Exact(QueryToken token) => token.Kind == QueryTokenKind.Term && (token.Quoted || token.Regex);
    }

    private static void RequireText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > CodeReadLimits.MaximumQueryTextLength)
            throw Invalid("Search text must contain 1–16384 characters.");
    }
    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);

    /// <summary>The failure of a parsed query the engine does not run, worded like the parser's own errors.</summary>
    internal static OperationFailure NotRun(QueryError reason) => Invalid(reason switch
    {
        QueryError.NoTerms => "The query has only short or common words, which are not searched. Put text in quotes to match it exactly, as in \"fn\".",
        QueryError.InvalidRegex => "The regular expression is not valid or is too complex.",
        QueryError.InvalidGlob => "A file pattern is not valid.",
        QueryError.TooDeep or QueryError.TooManyNodes or QueryError.TooManyPatterns or QueryError.TooMuchText or QueryError.TooLong
            or QueryError.TooManyTerms => "The query is too long or has too many parts.",
        _ => "This query is not supported."
    });

    private sealed class Parser
    {
        private readonly string _text;
        private readonly IReadOnlyList<QueryToken> _tokens;
        // The unions of positive scope filters in parentheses, by the index of the opening parenthesis.
        private readonly Dictionary<int, int> _unions;
        private readonly CodeCaseMode? _typedCase;
        private readonly CodeResultType? _typedType;
        private CodeCaseMode? _case;
        private CodeResultType? _type;
        // The patterntype: value; null without one, when the bare words of a file search are text nodes.
        private string? _patternType;
        private bool _select, _content;
        // select:symbol and select:symbol.<kind>, Sourcegraph's forms of type:symbol and type:symbol kind:<kind>.
        private bool _selectSymbol;
        private CodeSymbolKind? _selectKind;
        private readonly HashSet<string> _modifiers = new(StringComparer.Ordinal);
        private readonly List<ScopeClause> _scope = [];
        private CodeQueryOptions _options = new();
        // Whether the query has a "…" phrase.
        private bool _phrase;
        // The words of each text node, one per bare token, which the pattern and result types turn into leaves one by one.
        private readonly Dictionary<CodeText, IReadOnlyList<string>> _words = new(ReferenceEqualityComparer.Instance);
        private int _index, _depth, _wholeQuery;
        // The end of the tokens being read; the hoisted runs and the expression between them are read one at a time.
        private int _limit;
        private bool _meaningful;
        private QueryToken _current;

        public Parser(string text, CodeCaseMode? casing, CodeResultType? type)
        {
            _text = text;
            _tokens = Operators(QueryLexer.Read(text, negatedOperands: true));
            _unions = Unions(_tokens);
            _limit = _tokens.Count;
            _typedCase = casing;
            _typedType = type;
            _current = Next();
        }

        public ParsedCodeQuery Parse()
        {
            CodeQuery? result = null;
            // A whole text of or-joined positive scope filters is one union.
            if (Union(_tokens, 0, _tokens.Count) is { } whole)
            {
                if (Clause(_tokens, whole, _scope) is { } clause) _scope.Add(clause);
                _meaningful = true;
                _index = _tokens.Count;
                Advance();
            }
            else if (Hoist(_tokens, _unions) is var (lead, start, end, trail))
            {
                var children = new List<CodeQuery>();
                Add(Read(0, lead, () => Node(And())), true);
                Add(Read(start, end, () => Node(Or())), false);
                Add(Read(trail, _tokens.Count, () => Node(And())), true);
                result = children.Count switch { 0 => null, 1 => children[0], _ => new AllCode { Children = children.AsReadOnly() } };
                // The filters of a run join the expression's and, as if written beside it in parentheses.
                void Add(CodeQuery? query, bool run)
                {
                    if (query is AllCode all && run) children.AddRange(all.Children);
                    else if (query is not null) children.Add(query);
                }
                _index = _limit = _tokens.Count;
                Advance();
            }
            else result = Node(Or());
            if (_current.Kind != QueryTokenKind.End) throw Invalid("Unexpected token after the query.");
            if (!_meaningful) throw Invalid("Options such as case:, patterntype:, count: and timeout: alone are not a search query.");
            var casing = _case ?? _typedCase ?? CodeCaseMode.No;
            var type = _type ?? _typedType ?? (_selectSymbol ? CodeResultType.Symbol : CodeResultType.File);
            if (_select && type != CodeResultType.File) throw Invalid("select:repo applies only to type:file.");
            if (_selectSymbol && type != CodeResultType.Symbol) throw Invalid("select:symbol returns symbols, so it takes type:symbol or no type: option.");
            var query = Rewrite(result ?? new MatchAllCode(), casing, type);
            if (type is CodeResultType.File or CodeResultType.Path) query = Bind(query, null);
            var parsed = new ParsedCodeQuery { Query = query, Scope = _scope.AsReadOnly(), CaseMode = casing, ResultType = type, SelectRepository = _select,
                Options = _options };
            return type switch
            {
                CodeResultType.Symbol => parsed with { Query = new MatchAllCode(), Symbol = Symbol(query, casing) },
                CodeResultType.Repository => RepositoryTerms(query) ? parsed
                    : throw Invalid("type:repo matches pattern terms against repository names; only scope filters may accompany them."),
                _ => parsed
            };
        }

        // Applies the whole-query options to text, phrase, regex, file: and sym: nodes: the case of phrases and regexes, the pattern
        // type and the result type. A file search keeps its text nodes, or makes each of their words a phrase under patterntype:literal,
        // keyword and standard and a regex under patterntype:regexp, which leaves phrases as they are. type:path makes words and
        // phrases path literals, or path regexes under patterntype:regexp, and regexes path regexes. type:symbol and type:repo read
        // words and phrases as literals, or as regexes under patterntype:regexp.
        private CodeQuery Rewrite(CodeQuery query, CodeCaseMode casing, CodeResultType type) => query switch
        {
            CodeText text when type == CodeResultType.File && _patternType is null => text,
            CodeText text => All([.. Words(text, type).Select(x => Rewrite(x, casing, type))]),
            CodeLiteral { Field: CodeQueryField.Content } leaf when _patternType == "regexp" && type != CodeResultType.File =>
                new CodeRegex { Pattern = leaf.Text, Field = Field(leaf.Field), CaseMode = casing },
            CodeLiteral leaf => leaf with { Field = Field(leaf.Field), CaseMode = casing },
            CodeRegex leaf => leaf with { Field = Field(leaf.Field), CaseMode = casing },
            AllCode all => all with { Children = [.. all.Children.SelectMany(x => Rewrite(x, casing, type) is var rewritten && x is CodeText && rewritten is AllCode words
                ? words.Children : [rewritten])] },
            AnyCode any => any with { Children = any.Children.Select(x => Rewrite(x, casing, type)).ToArray() },
            NotCode not => not with { Inner = Rewrite(not.Inner, casing, type) },
            _ => query
        };
        private IEnumerable<CodeQuery> Words(CodeText text, CodeResultType type) => _words[text].Select(word =>
            type == CodeResultType.File && _patternType == "regexp" ? new CodeRegex { Pattern = word } : (CodeQuery)new CodeLiteral { Text = word });
        private static CodeQuery All(IReadOnlyList<CodeQuery> children) => children.Count == 1 ? children[0] : new AllCode { Children = children };
        private CodeQueryField Field(CodeQueryField field) => field == CodeQueryField.Content && (_type ?? _typedType) == CodeResultType.Path ? CodeQueryField.Path : field;

        // A group's kind: terms describe every sym: of the group and its nested groups outside not: kind:enum sym:route is an enum
        // whose name matches route, (kind:enum or kind:class) sym:route an enum or a class, -kind:enum sym:route a symbol of
        // another kind. Kinds never leave an or alternative, so (kind:enum sym:a) or sym:b binds only a. A kind: with no sym: in
        // its scope is a file filter, and so is a positive kind: for the alternatives of its group without a sym:: kind:enum
        // (sym:route or path) is an enum named like route, or a file that declares an enum and contains path. A -kind: there
        // would need a file without that kind in one alternative only, so it is rejected.
        private static CodeQuery Bind(CodeQuery query, BoundKinds? kinds) => query switch
        {
            AllCode all => BindAll(all, kinds),
            AnyCode any => any with { Children = any.Children.Select(x => Bind(x, kinds)).ToArray() },
            NotCode not => not with { Inner = Bind(not.Inner, null) },
            CodeRegex { Field: CodeQueryField.SymbolName } sym when kinds is not null => new CodeFilter { Filter = CodeFilterKind.SymbolRegex,
                Text = sym.Pattern, CaseMode = sym.CaseMode, SymbolKinds = kinds.Included, ExcludedSymbolKinds = kinds.Excluded },
            _ => query
        };
        private static CodeQuery BindAll(AllCode all, BoundKinds? inherited)
        {
            var included = new List<IReadOnlyList<CodeSymbolKind>>();
            var excluded = new List<CodeSymbolKind>();
            var terms = new List<CodeQuery>();
            var rest = new List<CodeQuery>();
            foreach (var child in all.Children)
            {
                if (KindSet(child) is { } set)
                {
                    included.Add(set);
                    terms.Add(child);
                }
                else if (child is NotCode { Inner: CodeFilter { Filter: CodeFilterKind.SymbolKind, SymbolKind: { } kind } }) excluded.Add(kind);
                else rest.Add(child);
            }
            if (included.Count + excluded.Count == 0 || !rest.Any(HasSymbol))
                return all with { Children = all.Children.Select(x => Bind(x, inherited)).ToArray() };
            if (included.Count > 1 || included.Count == 1 && inherited?.Included is not null)
                throw Invalid("A symbol has one kind; for a sym: of several kinds, use an or group such as (kind:enum or kind:class) sym:route.");
            // A bound sym: implies its kind in the file, so the kind: terms are file filters only for alternatives without a sym:.
            var everywhere = rest.Any(Matches);
            if (excluded.Count > 0 && !everywhere)
            {
                throw Invalid(
                    "-kind: describes the sym: terms of its group, so every alternative of the group needs a sym:; write it beside each sym:, as in (-kind:enum sym:route) or path.");
            }

            var bound = new BoundKinds
            {
                Included = included.SingleOrDefault() ?? inherited?.Included,
                Excluded = [.. (inherited?.Excluded ?? []).Concat(excluded).Distinct()],
            };
            var children = (everywhere ? [] : terms).Concat(rest.Select(x => Bind(x, bound))).ToArray();
            return children.Length == 1 ? children[0] : all with { Children = children };
        }
        // The kinds of kind:enum or (kind:enum or kind:class).
        private static IReadOnlyList<CodeSymbolKind>? KindSet(CodeQuery query) => query switch
        {
            CodeFilter { Filter: CodeFilterKind.SymbolKind, SymbolKind: { } kind } => [kind],
            AnyCode any when any.Children.All(x => x is CodeFilter { Filter: CodeFilterKind.SymbolKind, SymbolKind: not null }) =>
                [.. any.Children.Select(x => ((CodeFilter)x).SymbolKind!.Value).Distinct()],
            _ => null
        };
        // Whether the query has a sym: term outside not.
        private static bool HasSymbol(CodeQuery query) => query switch
        {
            CodeRegex { Field: CodeQueryField.SymbolName } => true,
            AllCode all => all.Children.Any(HasSymbol),
            AnyCode any => any.Children.Any(HasSymbol),
            _ => false
        };
        // Whether every match of the query matches one of its sym: terms.
        private static bool Matches(CodeQuery query) => query switch
        {
            CodeRegex { Field: CodeQueryField.SymbolName } => true,
            AllCode all => all.Children.Any(Matches),
            AnyCode any => any.Children.All(Matches),
            _ => false
        };
        private sealed record BoundKinds
        {
            // The kinds a symbol must have, any when null.
            public required IReadOnlyList<CodeSymbolKind>? Included { get; init; }
            public required IReadOnlyList<CodeSymbolKind> Excluded { get; init; }
        }

        // Words name one declaration in any order and naming style, a "…" phrase names consecutive words, and one word, a /…/
        // pattern or one sym: regex matches within the name.
        private SymbolQuery Symbol(CodeQuery query, CodeCaseMode casing)
        {
            var words = new List<string>();
            CodeRegex? regex = null;
            CodeRegex? name = null;
            CodeRegex? path = null;
            CodeSymbolKind? kind = null;
            string? language = null;
            if (_content) throw SymbolShape();
            foreach (var node in query is AllCode all ? all.Children : [query])
                switch (node)
                {
                    case CodeLiteral { Field: CodeQueryField.Content } literal: words.Add(literal.Text); break;
                    case CodeRegex { Field: CodeQueryField.Content } pattern when regex is null: regex = pattern; break;
                    case CodeRegex { Field: CodeQueryField.SymbolName } sym when name is null: name = sym; break;
                    case CodeRegex { Field: CodeQueryField.Path } file when path is null: path = file; break;
                    case CodeFilter { Filter: CodeFilterKind.SymbolKind, SymbolKind: { } value } when kind is null: kind = value; break;
                    case CodeFilter { Filter: CodeFilterKind.Language, Text: { } value } when language is null: language = value; break;
                    default: throw SymbolShape();
                }
            if (kind is { } written && _selectKind is { } selected && written != selected)
                throw Invalid($"select:symbol.{KindName(selected)} and kind:{KindName(written)} name different kinds, and a symbol has one kind.");
            var symbol = new SymbolQuery { Name = "", Match = SymbolNameMatch.Contains, CaseSensitive = casing == CodeCaseMode.Yes, Kind = kind ?? _selectKind,
                PathRegex = path?.Pattern, Language = language };
            if (name is not null)
                return words.Count == 0 && regex is null ? symbol with { Name = name.Pattern, Match = SymbolNameMatch.Regex }
                    : throw Invalid($"sym:{name.Pattern} is the symbol name, so type:symbol takes no other name; write sym:{name.Pattern} type:symbol, " +
                        "or the name words without sym:.");
            if (regex is not null)
                return words.Count == 0 ? symbol with { Name = regex.Pattern, Match = SymbolNameMatch.Regex } : throw SymbolShape();
            var phrase = _phrase;
            if (words.Count == 0 || phrase && words.Count != 1) throw SymbolShape();
            if (words.Count == 1 && !phrase) return symbol with { Name = words[0] };
            if (casing == CodeCaseMode.Yes) throw Invalid("type:symbol matches several words in any letter case; case:yes applies to one word or a /…/ pattern.");
            var tokens = words.SelectMany(NameTokens).ToArray();
            if (tokens.Length is 0 or > 16) throw Invalid("type:symbol accepts 1–16 words of letters and digits.");
            return symbol with { Name = string.Join(' ', tokens), Words = tokens, Phrase = phrase };
        }
        // The runs of ASCII letters, digits and non-ASCII characters, which name words compare at identifier-token starts.
        private static IEnumerable<string> NameTokens(string text)
        {
            var start = -1;
            for (var index = 0; index <= text.Length; index++)
            {
                var word = index < text.Length && (char.IsAsciiLetterOrDigit(text[index]) || text[index] > '\x7f');
                if (word && start < 0) start = index;
                else if (!word && start >= 0)
                {
                    yield return text[start..index];
                    start = -1;
                }
            }
        }
        private static OperationFailure SymbolShape() => Invalid("Symbols search takes one name: words, one \"phrase\", one /…/ pattern or one sym: filter. " +
            "You can add kind:, lang:, one file: and scope filters. It doesn't support or, not, content: or -file:.");
        private static bool RepositoryTerms(CodeQuery query) => query switch
        {
            MatchAllCode or CodeLiteral { Field: CodeQueryField.Content } or CodeRegex { Field: CodeQueryField.Content } => true,
            AllCode all => all.Children.All(RepositoryTerms),
            AnyCode any => any.Children.All(RepositoryTerms),
            NotCode not => RepositoryTerms(not.Inner),
            _ => false
        };

        // An operand of the grammar: a node, or the bare words of a run that holds nothing else, which a group adds to the run around
        // it; neither for a run of scope filters and options.
        private readonly record struct Operand
        {
            public CodeQuery? Node { get; init; }
            public IReadOnlyList<string>? Words { get; init; }
        }
        private CodeQuery? Node(Operand operand) => operand.Words is { } words ? Text(words) : operand.Node;
        private CodeText Text(IReadOnlyList<string> words)
        {
            var text = new CodeText { Text = string.Join(' ', words) };
            _words[text] = words;
            return text;
        }
        private static CodeQuery? Join(List<CodeQuery> children) => children.Count switch { 0 => null, 1 => children[0], _ => new AllCode { Children = children.AsReadOnly() } };

        private Operand Or()
        {
            var wholeStart = _wholeQuery;
            var first = And();
            if (_current.Kind != QueryTokenKind.Or) return first;
            var children = new List<CodeQuery?> { Node(first) };
            while (_current.Kind == QueryTokenKind.Or)
            {
                Advance();
                children.Add(Node(And()));
                if (_wholeQuery != wholeStart) throw WholeQuery();
            }
            if (children.Any(x => x is null)) throw Invalid("or requires a search operand on each side.");
            return new() { Node = new AnyCode { Children = children.Select(x => x!).ToArray() } };
        }
        // The clauses of the runs joined by AND; each run keeps its own text node.
        private Operand And()
        {
            var (children, words) = Run();
            if (_current.Kind != QueryTokenKind.And) return words is not null ? new() { Words = words } : new() { Node = Join(children) };
            while (_current.Kind == QueryTokenKind.And)
            {
                Advance();
                children.AddRange(Run().Children);
            }
            return new() { Node = Join(children) };
        }
        // The clauses of a run, its bare words one text node where the first of them stands; Words when that node is all of the run.
        private (List<CodeQuery> Children, IReadOnlyList<string>? Words) Run()
        {
            var children = new List<CodeQuery>();
            var words = new List<string>();
            var text = 0;
            do
            {
                var not = _current.Kind == QueryTokenKind.Not;
                if (not) Advance();
                var clause = Clause(not);
                if (clause.Words is { } bare)
                {
                    if (words.Count == 0) text = children.Count;
                    words.AddRange(bare);
                }
                else if (clause.Node is { } node) children.Add(node);
            }
            while (_current.Kind is QueryTokenKind.Term or QueryTokenKind.Filter or QueryTokenKind.Left or QueryTokenKind.Not);
            if (words.Count == 0) return (children, null);
            children.Insert(text, Text(words));
            return (children, children.Count == 1 ? words : null);
        }
        // A clause, negated by a NOT before it (not) or a - in its token.
        private Operand Clause(bool not)
        {
            var token = _current;
            if (not && token.Negated) throw Invalid("A clause can be negated only once.");
            var negated = not || token.Negated;
            if (token.Kind == QueryTokenKind.Left && _unions.TryGetValue(_index - 1, out var union))
            {
                if (negated)
                    throw Invalid("not cannot negate a union of scope filters; exclude each instead: "
                        + string.Join(' ', Union(_tokens, _index, union)!.Select(x => "-" + _text[_tokens[x].Start.._tokens[x].End])) + ".");
                if (_depth != 0) throw ScopeGroup(_index - 1);
                _wholeQuery++;
                _meaningful = true;
                if (Clause(_tokens, Union(_tokens, _index, union)!, _scope) is { } clause) _scope.Add(clause);
                _index = union + 1;
                Advance();
                return default;
            }

            if (token.Kind == QueryTokenKind.Left)
            {
                if (++_depth > CodeReadLimits.MaximumQueryDepth) throw Invalid("Search nesting exceeds 16 levels.");
                Advance();
                var group = Or();
                if (_current.Kind != QueryTokenKind.Right || group is { Node: null, Words: null }) throw Invalid("A nonempty group and closing parenthesis are required.");
                _depth--;
                Advance();
                return negated ? new() { Node = new NotCode { Inner = Node(group)! } } : group;
            }

            if (token.Kind is not (QueryTokenKind.Term or QueryTokenKind.Filter)) throw Invalid(not ? "not requires a search operand." : "A search operand is required.");
            Advance();
            if (token.Text.Length == 0) throw Invalid("Search operands cannot be empty.");
            if (token.Kind == QueryTokenKind.Term)
            {
                _meaningful = true;
                if (!token.Quoted && !token.Regex) return negated ? new() { Node = new NotCode { Inner = Text([token.Text]) } } : new() { Words = [token.Text] };
                _phrase |= token.Quoted;
                var pattern = Pattern(token.Text, token.Regex);
                return new() { Node = negated ? new NotCode { Inner = pattern } : pattern };
            }

            var filter = token.Filter!;
            if (filter.Role == CodeQueryFilterRole.Option)
            {
                if (_depth != 0 || negated) throw Invalid("count: and timeout: apply to the whole query; use them outside parentheses, without negation.");
                _options = Option(filter.Name, token.Text, _options, _modifiers);
                return default;
            }

            if (filter.Role == CodeQueryFilterRole.Modifier)
            {
                if (_depth != 0 || negated) throw Invalid("Case, type, pattern type and select options apply to the whole query; use them outside parentheses, without negation.");
                Modifier(filter.Name, token.Text);
                return default;
            }

            _meaningful = true;
            if (filter.Role == CodeQueryFilterRole.Scope)
            {
                if (_depth != 0) throw ScopeGroup(_index - 1);
                _wholeQuery++;
                if (Scope(filter.Name, token.Text, negated) is { } qualifier) AddScope(_scope, qualifier);
                return default;
            }

            if (filter.Role == CodeQueryFilterRole.Pattern) _content = true;
            CodeQuery node = filter.Name switch
            {
                "content" => Pattern(token.Text, token.Regex),
                "file" or "language" => FileFilter(filter.Name, token.Text),
                "sym" => new CodeRegex { Pattern = token.Text, Field = CodeQueryField.SymbolName },
                "kind" => new CodeFilter { Filter = CodeFilterKind.SymbolKind, SymbolKind = DeclarationKind(token.Text) },
                _ => throw Invalid("Unknown search filter.")
            };
            return new() { Node = negated ? new NotCode { Inner = node } : node };
        }
        private static CodeQuery Pattern(string text, bool regex) =>
            regex ? new CodeRegex { Pattern = text } : new CodeLiteral { Text = text };
        // A file: path regex, case-insensitive until the case: option applies, or a lang: language.
        internal static CodeQuery FileFilter(string name, string value) => name == "file"
            ? value.StartsWith("has.", StringComparison.Ordinal) ? throw Invalid("file:has.* predicates are not supported.")
                : new CodeRegex { Pattern = value, Field = CodeQueryField.Path }
            : new CodeFilter { Filter = CodeFilterKind.Language, Text = CodeLanguages.Resolve(value) };

        private void Modifier(string name, string value)
        {
            if (!_modifiers.Add(name)) throw Invalid($"The {name}: option may appear only once.");
            switch (name)
            {
                case "case":
                    var casing = value switch { "yes" => CodeCaseMode.Yes, "no" => CodeCaseMode.No, _ => throw Invalid("Case must be yes or no.") };
                    if (_typedCase is { } typed && typed != casing) throw Invalid("Conflicting search case options.");
                    _case = casing;
                    break;
                case "type":
                    var type = value switch
                    {
                        "file" => CodeResultType.File, "path" => CodeResultType.Path, "repo" => CodeResultType.Repository, "symbol" => CodeResultType.Symbol,
                        "diff" or "commit" => throw Invalid($"type:{value} is not supported; Corfedo has no diff or commit search."),
                        _ => throw Invalid("Type must be file, path, repo or symbol.")
                    };
                    if (_typedType is { } typedType && typedType != type) throw Invalid("Conflicting search result options.");
                    _type = type;
                    _meaningful = true;
                    break;
                case "patterntype":
                    _patternType = value is "keyword" or "standard" or "literal" or "regexp" ? value
                        : throw Invalid("Pattern type must be keyword, standard, literal or regexp.");
                    break;
                default:
                    if (value == "symbol" || value.StartsWith("symbol.", StringComparison.Ordinal))
                    {
                        if (_typedType is { } typedResult && typedResult != CodeResultType.Symbol) throw Invalid("Conflicting search result options.");
                        _selectSymbol = true;
                        _meaningful = true;
                        if (value != "symbol") _selectKind = DeclarationKind(value[7..]);
                        break;
                    }
                    if (value != "repo") throw Invalid($"select:{value} is not supported; only select:repo, select:symbol and select:symbol.<kind> are.");
                    _select = true;
                    _meaningful = true;
                    break;
            }
        }
        // The value of kind: or select:symbol.: a lowercase declaration kind.
        private static CodeSymbolKind DeclarationKind(string value)
        {
            var kinds = Enum.GetValues<CodeSymbolKind>().Where(CodeQueryMapping.Declares).ToArray();
            foreach (var kind in kinds)
                if (KindName(kind) == value) return kind;
            throw Invalid(value switch
            {
                "impl" => "An impl block declares nothing, so no query selects it; to find the type it implements, search its name with sym:.",
                "field" => "Corfedo has no field kind; the fields it indexes are variables or constants, so use kind:variable or kind:constant.",
                "enum-member" => "Corfedo has no enum-member kind; the enum members it indexes are constants, so use kind:constant.",
                _ => $"Unknown symbol kind; use one of {string.Join(", ", kinds.Select(KindName))}."
            });
        }
        private static string KindName(CodeSymbolKind kind) => kind.ToString().ToLowerInvariant();
        private static OperationFailure WholeQuery() => Invalid("Scope applies to the whole query. Write scope filters at the start or the end of the text, " +
            "as in repo:x a OR (b c). Several scopes are one union, such as (repo:a or org:b).");
        // Why the group around the token at index is not a union of scope filters.
        private OperationFailure ScopeGroup(int index)
        {
            var start = index;
            while (start > 0 && !(_tokens[start].Kind == QueryTokenKind.Left && _tokens[start].Depth == 0)) start--;
            var end = start + 1;
            while (end < _tokens.Count && !(_tokens[end].Kind == QueryTokenKind.Right && _tokens[end].Depth == 1)) end++;
            var inside = _tokens.Skip(start + 1).Take(end - start - 1).ToArray();
            if (inside.Any(x => x.Kind == QueryTokenKind.Term || x is { Kind: QueryTokenKind.Filter, Filter.Role: not CodeQueryFilterRole.Scope }))
                return Invalid("Scope applies to the whole query, so a group cannot mix scope filters with search terms; run one search for each scope, " +
                    "such as repo:a foo and repo:b bar.");
            if (inside.All(x => x.Depth == 1) && inside.Any(x => x is { Kind: QueryTokenKind.Filter, Negated: true }))
                return Invalid("Scope applies to the whole query, and a union of scopes takes positive filters; write exclusions outside it, " +
                    "as in (repo:a or repo:b) -repo:c.");
            return Invalid("Scope applies to the whole query; write scope filters outside parentheses, or one of several scopes as one group " +
                "of alternatives such as (repo:a or org:b), which cannot be nested or join filters with and.");
        }

        // The union of the scope filters at the indexes, or null when context:global makes it every repository. Such a union adds nothing to the
        // limit of 32 qualifiers, wherever it stands; a union itself has at most 32 alternatives, so no union compiles more patterns.
        internal static ScopeClause? Clause(IReadOnlyList<QueryToken> tokens, IReadOnlyList<int> indexes, IReadOnlyList<ScopeClause> scope)
        {
            var global = indexes.Any(x => tokens[x] is { Problem: null, Filter.Name: "context" } token
                && token.Text.Equals(SavedContextRules.Global, StringComparison.OrdinalIgnoreCase));
            if (indexes.Count > 32 || !global && scope.Sum(x => x.Alternatives.Count) + indexes.Count > 32) throw Invalid("At most 32 scope qualifiers are allowed.");
            var alternatives = indexes.Select(x => tokens[x]).Select(x => x.Problem is { } problem ? throw Invalid(problem) : Scope(x.Filter!.Name, x.Text, false)).ToArray();
            return global ? null : new() { Alternatives = alternatives! };
        }

        // Adds one qualifier within the limit of 32. Callers pass none for context:global, which narrows nothing and so never counts.
        internal static void AddScope(List<ScopeClause> scope, CodeScopeQualifier qualifier)
        {
            if (scope.Sum(x => x.Alternatives.Count) == 32) throw Invalid("At most 32 scope qualifiers are allowed.");
            scope.Add(qualifier);
        }

        // count: a positive number of results per page or all; timeout: a duration such as 500ms, 30s or 1m, from 1ms to 60s. Each at most once.
        internal static CodeQueryOptions Option(string name, string value, CodeQueryOptions options, HashSet<string> named)
        {
            if (!named.Add(name)) throw Invalid($"The {name}: option may appear only once.");
            if (name == "count")
            {
                if (value == "all") return options with { Count = int.MaxValue };
                return value.Length > 0 && value.All(char.IsAsciiDigit) && value.TrimStart('0').Length > 0
                    ? options with { Count = value.TrimStart('0').Length > 9 ? int.MaxValue : int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) }
                    : throw Invalid("count: takes a positive number of results or all.");
            }
            var duration = Duration(value);
            return duration is { } timeout && timeout >= TimeSpan.FromMilliseconds(1) && timeout <= TimeSpan.FromMilliseconds(CodeReadLimits.MaximumDeadlineMilliseconds)
                ? options with { Timeout = timeout }
                : throw Invalid("timeout: takes a duration up to 60s, such as 500ms, 30s or 1m.");
        }
        // A duration of numbers with the units ms, s, m or h, such as 1m30s or 1.5s; null when it is not one.
        private static TimeSpan? Duration(string value)
        {
            var match = System.Text.RegularExpressions.Regex.Match(value, @"^(?:(\d{1,6}(?:\.\d{1,3})?)(ms|s|m|h))+$");
            if (!match.Success) return null;
            var total = TimeSpan.Zero;
            for (var index = 0; index < match.Groups[1].Captures.Count; index++)
            {
                var amount = double.Parse(match.Groups[1].Captures[index].Value, System.Globalization.CultureInfo.InvariantCulture);
                total += match.Groups[2].Captures[index].Value switch
                {
                    "ms" => TimeSpan.FromMilliseconds(amount), "s" => TimeSpan.FromSeconds(amount), "m" => TimeSpan.FromMinutes(amount), _ => TimeSpan.FromHours(amount)
                };
            }
            return total;
        }

        // The qualifier of a scope filter, or null for context:global, which selects every repository as in Sourcegraph and so narrows nothing.
        internal static CodeScopeQualifier? Scope(string field, string value, bool excluded)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) throw Invalid("A nonempty scope qualifier without control characters is required.");
            switch (field)
            {
                case "repo":
                    if (value.StartsWith("has.", StringComparison.Ordinal))
                        throw Invalid("repo:has.* predicates are not supported. To search for the text, quote it: \"repo:has.…\".");
                    if (value.Contains('@'))
                        throw Invalid("repo:…@revision is not supported: Corfedo searches the one indexed revision of each repository. " +
                            "To search for the text, quote it: \"repo:…@…\".");
                    return new RepositoryScopeQualifier { Selector = new() { Pattern = value },
                        Matcher = RepositoryNameMatcher.CompileMatcher(value), Excluded = excluded };
                case "org":
                    return value.Length <= 512 ? new OrganizationScopeQualifier { Namespace = value, Excluded = excluded }
                        : throw Invalid("Organization names are limited to 512 characters.");
                case "context" when value.Equals(SavedContextRules.Global, StringComparison.OrdinalIgnoreCase):
                    return excluded ? throw Invalid("-context:global would leave out every repository; context:global is every repository, the same as no context.") : null;
                case "context":
                    return value.Length <= 200 ? new ContextScopeQualifier { Name = value, Excluded = excluded } : throw Invalid("Context names are limited to 200 characters.");
                case "affected_by":
                    return value.Length <= 256 && !value.Any(char.IsWhiteSpace) ? new AdvisoryScopeQualifier { Identifier = value, Excluded = excluded }
                        : throw Invalid("Advisory identifiers require 1–256 characters without whitespace.");
                case "archived" or "fork":
                    return value is "yes" or "no" or "only" ? new RepositoryMetadataScopeQualifier
                        { Field = field == "archived" ? RepositoryMetadataField.Archived : RepositoryMetadataField.Fork, Value = value, Excluded = excluded }
                        : throw Invalid($"{field}: must be yes, no or only.");
                case "visibility":
                    return value is "any" or "public" or "private" ? new RepositoryMetadataScopeQualifier
                        { Field = RepositoryMetadataField.Visibility, Value = value, Excluded = excluded }
                        : throw Invalid("visibility: must be any, public or private.");
            }

            // Dependency projections own constraint interpretation. Preserve its bounded text, including scoped package names and quoted
            // version ranges. The constraint starts at the first @ after the package name's first character, so a scoped npm name keeps its
            // @.
            var slash = value.IndexOf('/');
            var version = slash >= 0 && slash + 2 < value.Length ? value.IndexOf('@', slash + 2) : -1;
            var package = slash >= 0 ? value[(slash + 1)..(version < 0 ? value.Length : version)] : "";
            // No ecosystem's package names hold a version operator, so a constraint written without @ is reported with the corrected value.
            if (version < 0 && slash >= 1 && ConstraintStart(package) is > 0 and var start && package[start..].Trim() is { Length: > 0 } constraint)
            {
                var corrected = $"{value[..(slash + 1)]}{package[..start].TrimEnd()}@{constraint}";
                throw Invalid($"Versions go after @: {(excluded ? "-" : "")}depends_on:{(corrected.Any(char.IsWhiteSpace) ? $"\"{corrected}\"" : corrected)}");
            }

            if (slash is < 1 or > 32 || !value[..slash].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                || package.Length is < 1 or > 512 || package.Any(char.IsWhiteSpace) || value.Length > 1024
                || version >= 0 && string.IsNullOrWhiteSpace(value[(version + 1)..]))
                throw Invalid("Dependencies require ecosystem/package with an optional bounded @version constraint.");
            return new DependencyScopeQualifier { Ecosystem = value[..slash], Package = package,
                VersionConstraint = version < 0 ? null : value[(version + 1)..], Excluded = excluded };
        }

        // Where a version constraint starts in a package name: a comparison, separator or whitespace, or ~ before a digit or > (Go
        // module paths may hold ~ elsewhere); -1 when there is none.
        private static int ConstraintStart(string package)
        {
            for (var i = 0; i < package.Length; i++)
                if (package[i] is '<' or '>' or '=' or '!' or '^' or '|' or ',' || char.IsWhiteSpace(package[i])
                    || package[i] == '~' && i + 1 < package.Length && (char.IsAsciiDigit(package[i + 1]) || package[i + 1] == '>'))
                    return i;
            return -1;
        }

        private void Advance() => _current = Next();
        // Reads the tokens from start to end with read, which must take all of them.
        private CodeQuery? Read(int start, int end, Func<CodeQuery?> read)
        {
            if (start == end) return null;
            _index = start;
            _limit = end;
            Advance();
            var query = read();
            return _current.Kind == QueryTokenKind.End ? query : throw Invalid("Unexpected token after the query.");
        }
        // The next token; the grammar rejects a token with a problem when it reaches it.
        private QueryToken Next()
        {
            if (_index == _limit) return new() { Kind = QueryTokenKind.End, Start = 0, End = 0, Depth = 0 };
            var token = _tokens[_index++];
            return token.Problem is { } problem ? throw Invalid(problem) : token;
        }
    }
}
