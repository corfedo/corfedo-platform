using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Search;

// The tally of a search for the web interface: the files the search's text matches, in total, per repository and per language. It
// counts what type:file, type:path and select:repo searches of the text return; type:symbol and type:repo have no tally.
[Operation("search.tally", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record TallyCodeRequest : IOperation<TallyCodeResponse>
{
    [Key(0)] public required string Query { get; init; }
    [Key(1)] public SearchScope? Scope { get; init; }
}

// An incomplete tally's counts are lower bounds: a repository was not searched, a group stopped at the deadline or the work allowance,
// an artifact was unavailable, a file was over the size limit, or the scope lost a repository during the tally. A repository that lost
// access is in no count.
[MessagePackObject]
public sealed record TallyCodeResponse
{
    [Key(0)] public ulong Files { get; init; }
    // Repositories with a matching file, by descending count, then repository ID.
    [Key(1)] public IReadOnlyList<CodeTallyRepository> Repositories { get; init; } = [];
    // File language labels with a matching file, by descending count, then label.
    [Key(2)] public IReadOnlyList<CodeTallyLanguage> Languages { get; init; } = [];
    [Key(3)] public bool Complete { get; init; }
    // The repositories in scope the tally did not reach, by ascending ID. A group that stopped counts its repositories before the one
    // it stopped in completely and that one partly; neither is listed.
    [Key(4)] public IReadOnlyList<CodeTallyGap> NotSearched { get; init; } = [];
    // The query's texts that have only short or common words and were not searched, as on the search's pages.
    [Key(5)] public IReadOnlyList<string> UnsearchedTexts { get; init; } = [];
}

[MessagePackObject]
public sealed record CodeTallyRepository
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    // The canonical name.
    [Key(1)] public required string Repository { get; init; }
    [Key(2)] public required ulong Files { get; init; }
}

[MessagePackObject]
public sealed record CodeTallyLanguage
{
    // The engine's language label, as on file results.
    [Key(0)] public required string Language { get; init; }
    [Key(1)] public required ulong Files { get; init; }
}

// A repository in scope that the tally did not reach, with the cause a search reports for unavailable coverage.
[MessagePackObject]
public sealed record CodeTallyGap
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    // The canonical name.
    [Key(1)] public required string Repository { get; init; }
    [Key(2)] public required SearchCoverageFailure Failure { get; init; }
}
