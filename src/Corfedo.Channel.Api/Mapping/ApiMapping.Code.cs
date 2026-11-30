using App = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Api;

internal static partial class ApiMapping
{
    public static App.CodeByteRange ToApplication(CodeByteRange value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            Start = ApiNumbers.UInt64(value.Start),
            End = ApiNumbers.UInt64(value.End),
        };
    public static CodeByteRange ToPublic(App.CodeByteRange value) =>
        new()
        {
            Start = ApiNumbers.Format(value.Start),
            End = ApiNumbers.Format(value.End),
        };
    public static CodeLineRange ToPublic(App.CodeLineRange value) => new() { Start = value.Start, End = value.End };
    public static App.CodeLineSelection ToApplication(CodeLineSelection value) =>
        value is null ? throw ApiNumbers.Invalid() : new() { Start = value.Start, End = value.End };
    public static CodeLineSelection ToPublic(App.CodeLineSelection value) => new() { Start = value.Start, End = value.End };
    public static App.ReadCodeFileRequest ToApplication(ReadCodeFile value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            File = new() { Repository = value.Repository, Path = value.Path, Revision = value.Revision },
            Lines = value.Lines is { } lines ? ToApplication(lines) : null,
            Bytes = value.Bytes is { } bytes ? ToApplication(bytes) : null,
            MaximumBytes = value.MaximumBytes,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
        };
    public static ReadCodeFile ToPublic(App.ReadCodeFileRequest value) =>
        new()
        {
            Repository = value.File.Repository ?? throw ApiNumbers.Invalid(),
            Path = value.File.Path,
            Revision = value.File.Revision,
            Lines = value.Lines is { } lines ? ToPublic(lines) : null,
            Bytes = value.Bytes is { } bytes ? ToPublic(bytes) : null,
            MaximumBytes = value.MaximumBytes,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
        };
    public static CodeFileResult ToPublic(App.ReadCodeFileResponse value) =>
        new()
        {
            Status = ToPublic(value.Status),
            Repository = value.Repository,
            Path = value.Path,
            Revision = value.Revision,
            CurrentRevision = value.CurrentRevision,
            Language = value.Language,
            Content = value.Content,
            Bytes = value.Bytes is { } bytes ? ToPublic(bytes) : null,
            Lines = value.Lines is { } lines ? ToPublic(lines) : null,
            LineCount = value.LineCount,
            FileSizeBytes = ApiNumbers.Format(value.FileSizeBytes),
            Truncated = value.Truncated,
            LastLinePartial = value.LastLinePartial,
            ContentOmitted = value.ContentOmitted,
        };
    public static App.ListCodeSymbolsRequest ToApplication(ListCodeSymbols value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            File = new() { Repository = value.Repository, Path = value.Path, Revision = value.Revision },
            PageSize = value.PageSize,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.UInt64(maximumWorkUnitsValue) : null,
            Continuation = value.Continuation,
        };
    public static ListCodeSymbols ToPublic(App.ListCodeSymbolsRequest value) =>
        new()
        {
            Repository = value.File.Repository ?? throw ApiNumbers.Invalid(),
            Path = value.File.Path,
            Revision = value.File.Revision,
            PageSize = value.PageSize,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.Format(maximumWorkUnitsValue) : null,
            Continuation = value.Continuation,
        };
    public static CodeSymbol ToPublic(App.CodeSymbol value) =>
        new()
        {
            Id = value.Id,
            Name = value.Name,
            Kind = ToPublic(value.Kind),
            Bytes = ToPublic(value.Bytes),
            Lines = ToPublic(value.Lines),
            ParentId = value.ParentId,
        };
    public static CodeSymbolPage ToPublic(App.ListCodeSymbolsResponse value) =>
        new()
        {
            Status = ToPublic(value.Status),
            Repository = value.Repository,
            Path = value.Path,
            Revision = value.Revision,
            CurrentRevision = value.CurrentRevision,
            Symbols = value.Symbols.Select(item => ToPublic(item)).ToArray(),
            Execution = value.Execution is { } executionValue ? ToPublic(executionValue) : null,
            Continuation = value.Continuation,
        };
    public static App.ListCodeTreeRequest ToApplication(ListCodeTree value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            Repository = new() { Repository = value.Repository, Revision = value.Revision },
            Directory = value.Directory,
            PageSize = value.PageSize,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.UInt64(maximumWorkUnitsValue) : null,
            Continuation = value.Continuation,
        };
    public static ListCodeTree ToPublic(App.ListCodeTreeRequest value) =>
        new()
        {
            Repository = value.Repository.Repository ?? throw ApiNumbers.Invalid(),
            Directory = value.Directory,
            Revision = value.Repository.Revision,
            PageSize = value.PageSize,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.Format(maximumWorkUnitsValue) : null,
            Continuation = value.Continuation,
        };
    public static CodeTreeEntry ToPublic(App.CodeTreeEntry value) =>
        new()
        {
            Path = value.Path,
            Directory = value.Directory,
            SizeBytes = ApiNumbers.Format(value.SizeBytes),
        };
    public static CodeTreePage ToPublic(App.ListCodeTreeResponse value) =>
        new()
        {
            Status = ToPublic(value.Status),
            Repository = value.Repository,
            Revision = value.Revision,
            CurrentRevision = value.CurrentRevision,
            Entries = value.Entries.Select(item => ToPublic(item)).ToArray(),
            Execution = value.Execution is { } executionValue ? ToPublic(executionValue) : null,
            Continuation = value.Continuation,
        };
    public static App.ReadCodeChunksRequest ToApplication(ReadCodeChunks value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            File = new() { Repository = value.Repository, Path = value.Path, Revision = value.Revision },
            Spans = value.Spans.Select(item => ToApplication(item)).ToArray(),
            ContextLines = value.ContextLines,
            MaximumChunks = value.MaximumChunks,
            MaximumBytes = value.MaximumBytes,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.UInt64(maximumWorkUnitsValue) : null,
        };
    public static ReadCodeChunks ToPublic(App.ReadCodeChunksRequest value) =>
        new()
        {
            Repository = value.File.Repository ?? throw ApiNumbers.Invalid(),
            Path = value.File.Path,
            Revision = value.File.Revision,
            Spans = value.Spans.Select(item => ToPublic(item)).ToArray(),
            ContextLines = value.ContextLines,
            MaximumChunks = value.MaximumChunks,
            MaximumBytes = value.MaximumBytes,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.Format(maximumWorkUnitsValue) : null,
        };
    public static CodeSourceChunk ToPublic(App.CodeSourceChunk value) =>
        new()
        {
            Bytes = ToPublic(value.Bytes),
            Lines = ToPublic(value.Lines),
            Content = value.Content,
            Highlights = value.Highlights.Select(item => ToPublic(item)).ToArray(),
        };
    public static CodeChunkResult ToPublic(App.ReadCodeChunksResponse value) =>
        new()
        {
            Status = ToPublic(value.Status),
            Repository = value.Repository,
            Path = value.Path,
            Revision = value.Revision,
            CurrentRevision = value.CurrentRevision,
            Chunks = value.Chunks.Select(item => ToPublic(item)).ToArray(),
            Truncated = value.Truncated,
            Execution = value.Execution is { } executionValue ? ToPublic(executionValue) : null,
        };
    private static CodeReadStatus ToPublic(App.CodeReadStatus value) => value switch
    {
        App.CodeReadStatus.Found => CodeReadStatus.Found,
        App.CodeReadStatus.NotFound => CodeReadStatus.NotFound,
        App.CodeReadStatus.Stale => CodeReadStatus.Stale,
        App.CodeReadStatus.Unavailable => CodeReadStatus.Unavailable,
        _ => throw ApiNumbers.Invalid(),
    };
}
