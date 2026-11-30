using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Search.Query;

public static class CodeQueryMapping
{
    public static SearchAst Map(CodeQuery query, RepositoryDirectoryScope? directory = null)
    {
        var nodes = 0;
        var characters = 0;
        var maximumDepth = 0;
        var mapped = MapNode(query, 1, false);
        var filter = SearchScopeResolution.DirectoryFilter(directory);
        if (filter is null) return mapped;
        var path = MapNode(filter, 2, false);
        if (query is MatchAllCode) return path;
        if (query is AllCode)
        {
            mapped.AndNode.Children.Add(path);
            return mapped;
        }
        if (++nodes > CodeReadLimits.MaximumQueryNodes || maximumDepth >= CodeReadLimits.MaximumQueryDepth)
            throw Invalid("The directory restriction exceeds the search tree bounds.");
        return new() { AndNode = new() { Children = { mapped, path } } };

        SearchAst MapNode(CodeQuery node, int depth, bool anchored)
        {
            maximumDepth = Math.Max(maximumDepth, depth);
            if (node is null || ++nodes > CodeReadLimits.MaximumQueryNodes || depth > CodeReadLimits.MaximumQueryDepth)
            {
                throw Invalid("Search is limited to 1024 nodes and 16 levels.");
            }

            switch (node)
            {
                case MatchAllCode: return new() { MatchAll = new() };
                case AllCode all:
                    if (all.Children is not { Count: >= 2 and <= CodeReadLimits.MaximumQueryNodes } || !all.Children.Any(x => x is not NotCode))
                        throw Invalid("AND requires at least two operands and a positive anchor.");
                    return new() { AndNode = new() { Children = { all.Children.Select(x => MapNode(x, depth + 1, true)) } } };
                case AnyCode any:
                    if (any.Children is not { Count: >= 2 and <= CodeReadLimits.MaximumQueryNodes }) throw Invalid("OR requires at least two operands.");
                    return new() { OrNode = new() { Children = { any.Children.Select(x => MapNode(x, depth + 1, false)) } } };
                case NotCode not:
                    if (!anchored) throw Invalid("NOT must be a direct operand of a positively anchored AND.");
                    return new() { NotNode = new() { Inner = MapNode(not.Inner, depth + 1, false) } };
                case CodeText text:
                    return new() { Text = new() { Text = Text(text.Text, 16384) } };
                case CodeLiteral literal:
                    return new() { Literal = new() { Text = Text(literal.Text, 1024), Field = Field(literal.Field), CaseMode = Case(literal.CaseMode) } };
                case CodeRegex regex:
                    if (regex.Field is CodeQueryField.Extension or CodeQueryField.Language)
                        throw Invalid("Regex is unsupported for exact metadata fields.");
                    if (regex.Field is CodeQueryField.Path or CodeQueryField.SymbolName && LiteralEquivalent(regex.Pattern, regex.CaseMode))
                        return new() { Literal = new() { Text = Text(regex.Pattern, 256), Field = Field(regex.Field), CaseMode = Case(regex.CaseMode) } };
                    return new() { Regex = new() { Pattern = Text(regex.Pattern, 256), Field = Field(regex.Field), CaseMode = Case(regex.CaseMode) } };
                case CodeFilter filter:
                    if (filter.Filter == CodeFilterKind.SymbolKind)
                    {
                        if (filter.Text is not null || filter.SymbolKind is not { } kind || !Declares(kind) || filter.CaseMode is not null)
                            throw Invalid("A symbol-kind filter requires one declaration kind.");
                        return new() { Filter = new() { SymbolKind = (SymbolKind)filter.SymbolKind.Value } };
                    }
                    if (filter.SymbolKind is not null) throw Invalid("A text filter cannot specify a symbol kind.");
                    var value = Text(filter.Text, filter.Filter is CodeFilterKind.PathRegex or CodeFilterKind.PathGlob or CodeFilterKind.SymbolRegex ? 256 : 1024);
                    if (filter.CaseMode is not null
                        && filter.Filter is CodeFilterKind.PathContains or CodeFilterKind.PathGlob or CodeFilterKind.PathRegex or CodeFilterKind.Language)
                    {
                        throw Invalid("This engine filter has no case-sensitivity option; use an explicit field expression.");
                    }

                    var symbol = filter.Filter is CodeFilterKind.SymbolContains or CodeFilterKind.SymbolExact or CodeFilterKind.SymbolRegex;
                    var kinds = filter.SymbolKinds is not null || filter.ExcludedSymbolKinds is not null;
                    if (kinds && !symbol) throw Invalid("Only symbol-name filters can restrict symbol kinds.");
                    var casing = filter.CaseMode ?? CodeCaseMode.No;
                    if (kinds)
                    {
                        var bound = new SymbolFilter { Name = Name(filter.Filter, value, casing) };
                        bound.Kinds.AddRange(Kinds(filter.SymbolKinds));
                        bound.ExcludedKinds.AddRange(Kinds(filter.ExcludedSymbolKinds));
                        return new() { Filter = new() { Symbol = bound } };
                    }
                    return new() { Filter = filter.Filter switch
                    {
                        CodeFilterKind.PathContains => new() { PathContains = value }, CodeFilterKind.PathGlob => new() { PathGlob = value },
                        CodeFilterKind.PathRegex => new() { PathRegex = value }, CodeFilterKind.Language => new() { Language = value },
                        CodeFilterKind.SymbolContains or CodeFilterKind.SymbolExact or CodeFilterKind.SymbolRegex => new() { SymbolName = Name(filter.Filter, value, casing) },
                        _ => throw Invalid("Unknown search filter.")
                    } };
                default: throw Invalid("Unknown query expression.");
            }
        }
        string Text(string? value, int limit)
        {
            if (string.IsNullOrEmpty(value) || Encoding.UTF8.GetByteCount(value) > limit || (characters += Encoding.UTF8.GetByteCount(value)) > 65536)
                throw Invalid("Search operands exceed the UTF-8 byte limits (16384 text, 1024 literal, 256 regex, 65536 total).");
            return value;
        }
    }

    // A regex that selects what its literal selects is sent as the cheaper literal.
    private static SymbolNameMatcher Name(CodeFilterKind filter, string value, CodeCaseMode casing) => filter switch
    {
        CodeFilterKind.SymbolContains => new() { Contains = new() { Text = value, CaseMode = Case(casing) } },
        CodeFilterKind.SymbolExact => new() { ExactMatch = new() { Text = value, CaseMode = Case(casing) } },
        _ when LiteralEquivalent(value, casing) => new() { Contains = new() { Text = value, CaseMode = Case(casing) } },
        _ => new() { Regex = new() { Text = value, CaseMode = Case(casing) } }
    };
    private static IEnumerable<SymbolKind> Kinds(IReadOnlyList<CodeSymbolKind>? kinds)
    {
        if (kinds is null) return [];
        if (kinds.Any(x => !Declares(x)) || kinds.Distinct().Count() != kinds.Count) throw Invalid("Symbol kinds must be declaration kinds, each listed once.");
        return kinds.Select(x => (SymbolKind)x);
    }
    // Whether a query can select symbols of the kind: every defined kind except Impl, which declares nothing.
    internal static bool Declares(CodeSymbolKind kind) => Enum.IsDefined(kind) && kind != CodeSymbolKind.Impl;
    private static QueryField Field(CodeQueryField field) => field switch
    {
        CodeQueryField.Content => QueryField.Content,
        CodeQueryField.Path => QueryField.Path, CodeQueryField.Filename => QueryField.Filename,
        CodeQueryField.Extension => QueryField.Extension, CodeQueryField.SymbolName => QueryField.SymbolName,
        CodeQueryField.Language => QueryField.Language,
        _ => throw Invalid("Unknown query field.")
    };
    private static CaseMode Case(CodeCaseMode mode) => mode switch
    {
        CodeCaseMode.Yes => CaseMode.Yes, CodeCaseMode.No => CaseMode.No, _ => throw Invalid("Unknown case mode.")
    };

    /// <summary>
    /// Whether a path or symbol-name regex selects exactly the strings its literal substring selects: no metacharacter, and either
    /// case-sensitive matching or ASCII without k and s. The engine folds case-insensitive literals in ASCII only, while its
    /// case-insensitive regexes use Unicode simple case folding, where k also matches U+212A and s matches U+017F.
    /// </summary>
    internal static bool LiteralEquivalent(string pattern, CodeCaseMode mode) =>
        pattern.Length != 0 && pattern.IndexOfAny(['\\', '.', '+', '*', '?', '(', ')', '[', ']', '{', '}', '|', '^', '$']) < 0
        && (mode == CodeCaseMode.Yes || pattern.All(c => char.IsAscii(c) && c is not ('k' or 'K' or 's' or 'S')));
    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}
