using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Scope;
using Google.Protobuf;

namespace Corfedo.Features.Search.Execution;

/// <summary>Hashes engine bytes and sorted primitive scope inputs and clauses without binding live resolved membership.</summary>
public static class SearchIntent
{
    public static byte[] Hash(SearchAst query, SearchOptions options, SearchScope? scope, IReadOnlyList<ScopeClause> qualifiers) =>
        Hash("Corfedo.ClassicSubstring.Search.Intent.v1", query.ToByteArray(), options, scope, qualifiers);

    /// <summary>Binds the request's name, path regex and language with the options and scope inputs; scope, builds and bounds are unset.</summary>
    public static byte[] UsagesHash(FindUsagesRequest template, SearchOptions options, SearchScope? scope, IReadOnlyList<ScopeClause> qualifiers) =>
        Hash("Corfedo.Usages.Search.Intent.v1", template.ToByteArray(), options, scope, qualifiers);

    /// <summary>Binds a type:symbol lookup's name, kind, path regex, language and page bounds with the options and scope inputs; scope,
    /// builds, position and budget are unset.</summary>
    public static byte[] SymbolsHash(SymbolLookupRequest template, SearchOptions options, SearchScope? scope, IReadOnlyList<ScopeClause> qualifiers) =>
        Hash("Corfedo.Symbols.Search.Intent.v1", template.ToByteArray(), options, scope, qualifiers);

    private static byte[] Hash(string domain, byte[] input, SearchOptions options, SearchScope? scope, IReadOnlyList<ScopeClause> qualifiers)
    {
        scope ??= new();
        SearchScopeResolution.ValidateDirectory(scope.Directory);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(domain);
        WriteBytes(writer, input);
        WriteBytes(writer, options.ToByteArray());
        WriteSelectors(writer, scope.Repositories);
        WriteSelectors(writer, scope.ExcludedRepositories);
        writer.Write(scope.ContextIds is not null);
        var contexts = scope.ContextIds?.Distinct().Order().ToArray() ?? [];
        writer.Write(contexts.Length);
        foreach (var context in contexts) writer.Write(context.ToByteArray(bigEndian: true));
        writer.Write(scope.Directory is not null);
        if (scope.Directory is { } directory)
        {
            writer.Write(directory.RepositoryId);
            writer.Write(directory.Prefix);
        }
        // The clause count, then each clause's alternatives, sorted and length-prefixed, so (repo:a or repo:b) and repo:a repo:b differ.
        var clauses = qualifiers.Select(Clause).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        writer.Write(clauses.Length);
        foreach (var clause in clauses) writer.Write(clause);
        writer.Flush();
        return SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }

    public static void RequireMatch(byte[] expected, byte[] actual)
    {
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new OperationFailure(FailureCode.InvalidArgument, "The continuation belongs to different query options or scope.");
    }

    internal static void WriteBytes(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static void WriteSelectors(BinaryWriter writer, IReadOnlyList<RepositorySelector>? selectors)
    {
        writer.Write(selectors is not null);
        var values = selectors?.Select(Selector).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() ?? [];
        writer.Write(values.Length);
        foreach (var value in values) writer.Write(value);
    }

    private static string Selector(RepositorySelector selector)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        switch (selector)
        {
            case RepositoryIdSelector id:
                writer.Write((byte)1);
                writer.Write(id.RepositoryId);
                break;
            case RepositoryNameSelector name:
                writer.Write((byte)2);
                WriteName(name.Provider, name.ForgeOrigin, name.Name);
                break;
            case RepositoryGlobSelector glob:
                writer.Write((byte)3);
                WriteName(glob.Provider, glob.ForgeOrigin, glob.Pattern);
                break;
            case RepositoryRegexSelector regex:
                writer.Write((byte)4);
                writer.Write(regex.Pattern);
                break;
            default: throw Invalid();
        }
        writer.Flush();
        return Convert.ToHexString(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));

        void WriteName(string? provider, string? origin, string value)
        {
            writer.Write(provider is not null);
            if (provider is not null) writer.Write(provider);
            writer.Write(origin is not null);
            if (origin is not null) writer.Write(origin);
            writer.Write(value);
        }
    }

    private static string Clause(ScopeClause clause)
    {
        var values = clause.Alternatives.Select(Qualifier).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return values.Length + ";" + string.Concat(values.Select(x => x.Length + ":" + x));
    }

    private static string Qualifier(CodeScopeQualifier qualifier) => (qualifier.Excluded ? "exclude:" : "include:") + qualifier switch
    {
        RepositoryScopeQualifier repository => "repo:" + Selector(repository.Selector),
        ContextScopeQualifier context => "context:" + context.Name,
        OrganizationScopeQualifier organization => "org:" + organization.Namespace,
        RepositoryMetadataScopeQualifier metadata => "metadata:" + metadata.Field + ":" + metadata.Value,
        DependencyScopeQualifier dependency => "depends_on:" + SearchScopeResolution.Value(dependency),
        AdvisoryScopeQualifier advisory => "affected_by:" + advisory.Identifier,
        _ => throw Invalid()
    };

    /// <summary>Binds type:repo pages to their name terms (with their case), options and scope inputs.</summary>
    public static byte[] RepositoryNameHash(CodeQuery terms, SearchOptions options, SearchScope? scope, IReadOnlyList<ScopeClause> qualifiers) =>
        Hash("Corfedo.RepositoryName.Search.Intent.v1", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(terms), options, scope, qualifiers);
    private static OperationFailure Invalid() => new(FailureCode.InvalidArgument, "Invalid continuation scope.");
}
