using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// type:repo: pattern terms match the canonical names of the authorized, scoped repositories, without engine calls. Pages follow
/// repository identity; the continuation position is the last delivered repository ID.
/// </summary>
internal static class RepositoryNameSearch
{
    public static (CodeSearchPage Page, ReadContinuation? Next) Page(ParsedCodeQuery parsed, SearchScope? scope, PreparedCodeRead read,
        ReadContinuation? previous, SearchOptions options)
    {
        var intent = SearchIntent.RepositoryNameHash(parsed.Query, options, scope, parsed.Scope);
        long after = 0;
        if (previous is not null)
        {
            SearchIntent.RequireMatch(previous.IntentHash, intent);
            if (previous.Position.Length != 8 || (after = BinaryPrimitives.ReadInt64BigEndian(previous.Position)) <= 0)
                throw new OperationFailure(FailureCode.InvalidArgument, "Invalid search continuation position.");
        }
        var names = read.Selection!.View.Included;
        var work = RepositoryScopeResolution.MaximumMatchWork;
        var regexes = Compile(parsed.Query);
        var matches = names.Where(x => Matches(parsed.Query, regexes, RepositoryScopeResolution.CanonicalName(x.ForgeOrigin, x.Name), ref work))
            .OrderBy(x => x.RepositoryId).ToArray();
        var page = matches.Where(x => x.RepositoryId > after).Take((int)options.PageSize).ToArray();
        var next = page.Length != 0 && matches[^1].RepositoryId > page[^1].RepositoryId
            ? ContentContinuation.Next(ReadContinuationKind.Search, intent, Position(page[^1].RepositoryId), read, previous) : null;
        var result = new CodeSearchPage
        {
            Status = CodeSearchStatus.Complete,
            ResultType = CodeResultType.Repository,
            Results = page.Select(x => (CodeSearchResult)new CodeRepositorySearchResult
            {
                RepositoryId = x.RepositoryId,
                Repository = RepositoryScopeResolution.CanonicalName(x.ForgeOrigin, x.Name),
            }).ToArray(),
            Scope = read.Selection.Summary(),
        };
        return (result with { RepositoryTable = SearchRepositoryTable.Build(read.Selection, result) }, next);
    }

    private static byte[] Position(long repositoryId)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, repositoryId);
        return bytes;
    }

    // Validates the query shape and compiles its regexes; they run in linear time with the query's case.
    private static Dictionary<CodeRegex, Regex> Compile(CodeQuery query)
    {
        var regexes = new Dictionary<CodeRegex, Regex>(ReferenceEqualityComparer.Instance);
        Add(query);
        return regexes;

        void Add(CodeQuery node)
        {
            switch (node)
            {
                case MatchAllCode or CodeLiteral: break;
                case AllCode all: foreach (var child in all.Children) Add(child); break;
                case AnyCode any: foreach (var child in any.Children) Add(child); break;
                case NotCode not: Add(not.Inner); break;
                case CodeRegex regex: regexes[regex] = Regex(regex); break;
                default: throw new OperationFailure(FailureCode.InvalidArgument, "type:repo accepts only pattern terms.");
            }
        }
    }
    private static Regex Regex(CodeRegex regex)
    {
        if (regex.Pattern.Length > 256) throw new OperationFailure(FailureCode.InvalidArgument, "Repository name regular expressions are limited to 256 characters.");
        try
        {
            return new Regex(regex.Pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
                | (regex.CaseMode == CodeCaseMode.Yes ? RegexOptions.None : RegexOptions.IgnoreCase));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "Invalid repository name regular expression; backreferences and lookaround are not supported.");
        }
    }
    // Literals are case-folded substrings unless the query is case-sensitive.
    private static bool Matches(CodeQuery query, Dictionary<CodeRegex, Regex> regexes, string name, ref long work)
    {
        switch (query)
        {
            case AllCode all:
                foreach (var child in all.Children) if (!Matches(child, regexes, name, ref work)) return false;
                return true;
            case AnyCode any:
                foreach (var child in any.Children) if (Matches(child, regexes, name, ref work)) return true;
                return false;
            case NotCode not: return !Matches(not.Inner, regexes, name, ref work);
            case CodeLiteral literal:
                RepositoryScopeResolution.Spend(ref work, name.Length);
                return name.Contains(literal.Text, literal.CaseMode == CodeCaseMode.Yes ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            case CodeRegex regex: return RepositoryNameMatcher.Matches(regexes[regex], name, ref work);
            default: return true;
        }
    }
}
