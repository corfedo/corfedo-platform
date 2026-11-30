using System.Text;

namespace Corfedo.Features.Search.Query;

internal enum QueryTokenKind { End, Term, Filter, Left, Right, And, Or, Not }

/// <summary>A token of search text with its source span and the group depth at it.</summary>
internal sealed record QueryToken
{
    public required QueryTokenKind Kind { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    // The parentheses opened and not yet closed before the token; a closing parenthesis counts inside the group it closes.
    public required int Depth { get; init; }
    // Term: the literal, the unquoted phrase or the /…/ pattern. Filter: the value, unquoted. Operators: the word as written.
    public string Text { get; init; } = "";
    public bool Regex { get; init; }
    public bool Quoted { get; init; }
    public CodeQueryFilter? Filter { get; init; }
    // A filter, or with negated operands a phrase, a regex or an opening parenthesis, written directly after -.
    public bool Negated { get; init; }
    // Why the grammar rejects the token.
    public string? Problem { get; init; }
}

/// <summary>
/// Splits search text into the tokens of the Sourcegraph keyword syntax without failing; the parser reads them. Parentheses at the start of
/// a token open and close groups; a closing parenthesis inside a word closes a group only when the word did not open it. "…" is a phrase
/// with Sourcegraph's escapes; a single quote is part of a word. A /…/ ending at a slash before whitespace, a closing parenthesis or the
/// end is a regular expression. A known name before a colon starts a filter; names of two or more letters match in any letter case,
/// one-letter aliases only in lowercase, so C:\Users stays text. The search page's lexer (Corfedo.Channel.Web client,
/// <c>features/search/query/lexer.ts</c>) is a port of this one with the same token boundaries and depth; a change to a rule here changes
/// it there in the same commit. With negated operands, as the parser reads text, a - directly before a phrase, a regex or an opening
/// parenthesis negates it; without them such a - starts a word.
/// </summary>
internal static class QueryLexer
{
    public static IReadOnlyList<QueryToken> Read(string text, bool negatedOperands = false)
    {
        var tokens = new List<QueryToken>();
        var position = 0;
        var depth = 0;
        while (true)
        {
            while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
            if (position == text.Length) return tokens;
            var token = Next(text, ref position, depth, negatedOperands);
            if (token.Kind == QueryTokenKind.Left) depth++;
            else if (token.Kind == QueryTokenKind.Right && depth > 0) depth--;
            tokens.Add(token);
        }
    }

    private static QueryToken Next(string text, ref int position, int depth, bool negatedOperands)
    {
        var start = position;
        if (negatedOperands && text[position] == '-' && position + 1 < text.Length && text[position + 1] is '(' or '"' or '/')
        {
            var after = position + 1;
            var operand = Next(text, ref after, depth, false);
            if (operand.Kind == QueryTokenKind.Left || operand is { Kind: QueryTokenKind.Term, Problem: null } && (operand.Quoted || operand.Regex))
            {
                position = after;
                return operand with { Start = start, Negated = true };
            }
        }

        if (text[position] is '(' or ')')
        {
            var left = text[position++] == '(';
            return new() { Kind = left ? QueryTokenKind.Left : QueryTokenKind.Right, Start = start, End = position, Depth = depth };
        }

        if (text[position] == '"')
        {
            if (Quoted(text, ref position, null) is { } phrase)
                return new() { Kind = QueryTokenKind.Term, Start = start, End = position, Depth = depth, Text = phrase.Value, Quoted = true };
            while (position < text.Length && !char.IsWhiteSpace(text[position])) position++;
            return new() { Kind = QueryTokenKind.Term, Start = start, End = position, Depth = depth, Text = text[start..position],
                Problem = "Unterminated quoted search operand." };
        }

        var negated = text[position] == '-';
        var name = position + (negated ? 1 : 0);
        var end = name;
        while (end < text.Length && (char.IsAsciiLetter(text[end]) || text[end] == '_')) end++;
        if (end > name && end < text.Length && text[end] == ':')
        {
            var field = end - name > 1 ? text[name..end].ToLowerInvariant() : text[name..end];
            if (CodeQuerySyntax.Unsupported.TryGetValue(field, out var reason))
            {
                var word = Word(text, ref position, false, depth);
                return new() { Kind = QueryTokenKind.Term, Start = start, End = position, Depth = depth, Text = word,
                    Problem = $"The {field}: filter is not supported: {reason}. To search for the text, quote it: \"{field}:…\"." };
            }

            if (CodeQuerySyntax.Find(field) is { } filter)
            {
                var problem = negated && !filter.Negatable ? $"The {field}: option cannot be negated." : null;
                position = end + 1;
                if (position == text.Length || char.IsWhiteSpace(text[position]) || text[position] == ')')
                    return new() { Kind = QueryTokenKind.Term, Start = start, End = position, Depth = depth, Text = text[start..position],
                        Problem = problem ?? $"The {field}: filter requires a value." };
                var token = new QueryToken { Kind = QueryTokenKind.Filter, Start = start, End = position, Depth = depth, Filter = filter, Negated = negated };
                if (text[position] == '"')
                {
                    // An unterminated quoted value runs to the end of the text, which no other token then covers.
                    if (Quoted(text, ref position, field) is not { } value)
                    {
                        position = text.Length;
                        return token with { End = text.Length, Problem = problem ?? "Unterminated quoted search operand." };
                    }

                    return token with { End = position, Text = value.Value, Quoted = true, Problem = problem ?? value.Problem };
                }

                if (filter.Name == "content" && Regex(text, ref position) is { } contentPattern)
                    return token with { End = position, Text = contentPattern, Regex = true, Problem = problem };
                var filterValue = Word(text, ref position, filter.Name is "file" or "sym" or "repo" || filter.Name == "content" && text[position] == '/', depth);
                return token with { End = position, Text = filterValue, Problem = problem };
            }
        }

        if (Regex(text, ref position) is { } regex)
            return new() { Kind = QueryTokenKind.Term, Start = start, End = position, Depth = depth, Text = regex, Regex = true };
        var term = Word(text, ref position, text[position] == '/', depth);
        var kind = term.ToLowerInvariant() switch
        {
            "and" => QueryTokenKind.And, "or" => QueryTokenKind.Or, "not" => QueryTokenKind.Not, _ => QueryTokenKind.Term
        };
        return new() { Kind = kind, Start = start, End = position, Depth = depth, Text = term };
    }

    // The "…" at the position, which it reads past, or null when it is unterminated.
    private static (string Value, string? Problem)? Quoted(string text, ref int position, string? field)
    {
        var escaped = false;
        for (var index = position + 1; index < text.Length; index++)
        {
            if (!escaped && text[index] == '"')
            {
                var quoted = text[position..(index + 1)];
                position = index + 1;
                return Unquote(quoted, field);
            }
            escaped = !escaped && text[index] == '\\';
        }
        return null;
    }

    // Sourcegraph's quoted-string escapes: \" and \\ stand for the quote and the backslash, \n, \r and \t for their control
    // characters, and \a, \b, \f and \v stay as written. Any other backslash stays literal in a pattern, so "eng\Versions.props" is
    // the text eng\Versions.props; in the value of a filter (field) it is a problem.
    private static (string Value, string? Problem) Unquote(string quoted, string? field)
    {
        var text = new StringBuilder(quoted.Length);
        string? problem = null;
        for (var index = 1; index < quoted.Length - 1; index++)
        {
            var c = quoted[index];
            if (c != '\\')
            {
                text.Append(c);
                continue;
            }
            var escaped = quoted[++index];
            switch (escaped)
            {
                case '\\': text.Append(escaped); break;
                case '"': text.Append(escaped); break;
                case 'n': text.Append('\n'); break;
                case 'r': text.Append('\r'); break;
                case 't': text.Append('\t'); break;
                case 'a' or 'b' or 'f' or 'v': text.Append('\\').Append(escaped); break;
                default:
                    if (field is not null)
                        problem ??= $"The quoted {field}: value has the unknown escape \\{escaped}; write \\\\ for a backslash.";
                    text.Append('\\').Append(escaped);
                    break;
            }
        }
        return (text.ToString(), problem);
    }

    // The pattern of a closed /…/ at the position, which it reads past, or null.
    private static string? Regex(string text, ref int position)
    {
        var end = text[position] == '/' ? RegexEnd(text, position) : -1;
        if (end < 0) return null;
        var pattern = SlashRegex(text[position..end]);
        if (pattern is not null) position = end;
        return pattern;
    }

    // The position after the slash that closes a /…/ starting at start, or -1. As in Sourcegraph, the regex runs to a slash
    // followed by whitespace, a closing parenthesis or the end of the text, so it may contain spaces and quotes; escaped
    // characters and character classes are skipped, so inner slashes need no escaping where they cannot end the regex. A class
    // that never closes hides no slash: the regex then runs to its first closing slash, and its pattern is reported as invalid.
    private static int RegexEnd(string text, int start)
    {
        var end = RegexEnd(text, start, classes: true);
        return end >= 0 ? end : RegexEnd(text, start, classes: false);
    }

    private static int RegexEnd(string text, int start, bool classes)
    {
        var characterClass = false;
        for (var index = start + 1; index < text.Length; index++)
        {
            var c = text[index];
            if (c == '\\')
            {
                index++;
                continue;
            }
            if (classes && c == '[') characterClass = true;
            else if (classes && c == ']') characterClass = false;
            else if (c == '/' && !characterClass && index > start + 1
                && (index + 1 == text.Length || char.IsWhiteSpace(text[index + 1]) || text[index + 1] == ')'))
                return index + 1;
        }
        return -1;
    }

    // Reads to whitespace or a quote. A closing parenthesis inside a group ends the word unless the word opened it; regex words
    // skip escaped characters and character classes. A class that never closes is not skipped, so it cannot take the rest of the
    // query into the word.
    private static string Word(string text, ref int position, bool regex, int depth)
    {
        var start = position;
        var embedded = 0;
        var characterClass = false;
        while (position < text.Length)
        {
            var c = text[position];
            if (regex && c == '\\' && position + 1 < text.Length)
            {
                position += 2;
                continue;
            }
            if (regex && c == '[') characterClass = characterClass || ClassCloses(text, position);
            else if (regex && c == ']') characterClass = false;
            if (!characterClass)
            {
                if (char.IsWhiteSpace(c) || c == '"') break;
                if (c == '(') embedded++;
                else if (c == ')')
                {
                    if (embedded == 0 && depth != 0) break;
                    if (embedded > 0) embedded--;
                }
            }
            position++;
        }
        return text[start..position];
    }

    // Whether an unescaped ] follows the [ at the position.
    private static bool ClassCloses(string text, int position)
    {
        for (var index = position + 1; index < text.Length; index++)
        {
            if (text[index] == '\\') index++;
            else if (text[index] == ']') return true;
        }
        return false;
    }

    // A word is a regex when it starts and ends with an unescaped slash with at least one character between; \/ is a slash.
    private static string? SlashRegex(string word)
    {
        if (word.Length < 3 || word[0] != '/' || word[^1] != '/') return null;
        var pattern = new StringBuilder();
        for (var index = 1; index < word.Length - 1; index++)
        {
            if (word[index] != '\\')
            {
                pattern.Append(word[index]);
                continue;
            }
            if (index + 1 == word.Length - 1) return null;
            if (word[++index] != '/') pattern.Append('\\');
            pattern.Append(word[index]);
        }
        return pattern.ToString();
    }
}
