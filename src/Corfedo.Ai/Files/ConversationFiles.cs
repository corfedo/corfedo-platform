using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Corfedo.Ai.Conversations;
using Corfedo.Ai.Runs;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Files;

public enum FileWriteMode { Replace = 0, Append = 1 }

/// <summary>One replacement of a file edit: <see cref="Old"/> occurs once, or every occurrence is replaced with <see cref="ReplaceAll"/>.</summary>
public sealed record FileEdit
{
    public required string Old { get; init; }
    public required string New { get; init; }
    public bool ReplaceAll { get; init; }
}

/// <summary>
/// A write of a conversation file by a tool invocation of a run: new content, appended content or edits, based on <see cref="Version"/> (absent
/// creates the file). <see cref="Position"/> orders the invocation's writes.
/// </summary>
public sealed record FileWrite
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
    public required Guid ToolInvocationId { get; init; }
    public required int Position { get; init; }
    public required string Path { get; init; }
    public int? Version { get; init; }
    public string? Content { get; init; }
    public FileWriteMode Mode { get; init; }
    // Edits instead of content; they need a base version.
    public IReadOnlyList<FileEdit>? Edits { get; init; }
    public string? MediaType { get; init; }
}

/// <summary>A committed version: its line count and size, the replacements of an edit and the citation keys that name no evidence.</summary>
public sealed record FileWritten
{
    public required string Path { get; init; }
    public required int Version { get; init; }
    public required int LineCount { get; init; }
    public required long Size { get; init; }
    // Null when the invocation wrote this version before and got it back.
    public int? Replacements { get; init; }
    public required IReadOnlyList<string> Unresolved { get; init; }
}

/// <summary>A refused file operation: a code the model can act on and, for a stale or existing path, the current version.</summary>
public sealed record FileRefusal
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public int? CurrentVersion { get; init; }

    public const string StaleVersion = "stale_version", NotFound = "file_not_found", TooLarge = "file_too_large", Full = "files_full",
        EditNotFound = "edit_not_found", EditAmbiguous = "edit_ambiguous", InvalidArgument = "invalid_argument";

    public static FileRefusal Of(string code, string message, int? current = null) => new() { Code = code, Message = message, CurrentVersion = current };
}

/// <summary>A write's outcome: the version, a refusal, or neither when the run is no longer open or the invocation not started.</summary>
public sealed record FileWriteOutcome
{
    public FileWritten? Written { get; init; }
    public FileRefusal? Refused { get; init; }
}

/// <summary>A current version as listed.</summary>
public sealed record ConversationFileEntry
{
    public required string Path { get; init; }
    public required int Version { get; init; }
    public required string MediaType { get; init; }
    public required int LineCount { get; init; }
    public required long Size { get; init; }
    public Guid? RunId { get; init; }
    public required DateTimeOffset WrittenAt { get; init; }
}

/// <summary>
/// The files of a conversation: its agents' working area. Every write creates a new version of its path, based on the version it names, and
/// commits only while that version is still current (optimistic versioning); creating a path that exists fails alike. Writes of one
/// conversation serialize on its workspace row, created with the first write. A tool invocation's writes are keyed by their position, so an
/// invocation that runs again gets back the versions it wrote. A version's <c>cite:</c> links are resolved to citation rows when it is
/// written; keys that name no evidence of the conversation are returned. Bounds: 8 MiB per version, 64 MiB of current versions per
/// conversation, paths of at most 1,024 characters.
/// </summary>
internal static partial class ConversationFiles
{
    public const int MaximumVersionBytes = 8 << 20, MaximumPathLength = WorkspaceFile.MaximumPathLength, MaximumCitations = 1000;
    public const long MaximumConversationBytes = 64L << 20;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9!#$&^_.+-]{0,99}/[a-z0-9][a-z0-9!#$&^_.+-]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex MediaTypeShape();

    /// <summary>Why a path is not a file path: relative, segments separated by <c>/</c>, none empty, <c>.</c> or <c>..</c>, no control characters.</summary>
    public static string? InvalidPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "A path names a file, for example notes.md or data/deps.csv.";
        if (path.Length > MaximumPathLength) return $"A path has at most {MaximumPathLength} characters.";
        if (path.Any(char.IsControl) || path.Contains('\\')) return "A path has no control characters or backslashes; separate directories with /.";
        if (path.Split('/').Any(x => x.Length == 0 || x is "." or ".."))
            return "A path is relative and its parts are not empty, . or ..; for example data/deps.csv.";
        return null;
    }

    /// <summary>The media type of a new path without one given: by its extension, plain text otherwise.</summary>
    public static string MediaType(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".md" or ".markdown" => "text/markdown",
        ".csv" => "text/csv",
        ".tsv" => "text/tab-separated-values",
        ".json" => "application/json",
        ".yaml" or ".yml" => "application/yaml",
        ".mmd" or ".mermaid" => "text/vnd.mermaid",
        ".html" or ".htm" => "text/html",
        ".svg" => "image/svg+xml",
        ".xml" => "application/xml",
        _ => "text/plain"
    };

    /// <summary>Lines of a text: its line breaks, and one more when it does not end with one.</summary>
    public static int LineCount(string text) => text.Length == 0 ? 0 : text.Count(x => x == '\n') + (text[^1] == '\n' ? 0 : 1);

    /// <summary>A version's text; versions are written from text, so their content is UTF-8.</summary>
    public static string Text(byte[] content) => Encoding.UTF8.GetString(content);

    /// <summary>The conversation of a run.</summary>
    public static async Task<Guid?> ConversationAsync(CorfedoDbContext db, Guid tenant, Guid run, CancellationToken cancellationToken) =>
        await db.AgentRuns.AsNoTracking().Where(x => x.TenantId == tenant && x.Id == run).Select(x => (Guid?)x.ConversationId).SingleOrDefaultAsync(cancellationToken);

    /// <summary>The current version of every path under <paramref name="prefix"/> in path order, one page, and their number.</summary>
    public static async Task<(IReadOnlyList<ConversationFileEntry> Files, int Total)> ListAsync(CorfedoDbContext db, Guid tenant, Guid conversation,
        string? prefix, int skip, int take, CancellationToken cancellationToken)
    {
        var current = Current(db, tenant, conversation);
        if (!string.IsNullOrEmpty(prefix)) current = current.Where(x => x.Path.StartsWith(prefix));
        var total = await current.CountAsync(cancellationToken);
        var files = await current.OrderBy(x => x.Path).Skip(skip).Take(take).Select(x => new ConversationFileEntry
        {
            Path = x.Path, Version = x.Version, MediaType = x.MediaType, LineCount = x.LineCount, Size = x.ByteSize, RunId = x.RunId, WrittenAt = x.CreatedAt
        }).ToListAsync(cancellationToken);
        return (files, total);
    }

    /// <summary>Every version of every path, newest first per path, without content.</summary>
    public static async Task<IReadOnlyList<ConversationFileEntry>> VersionsAsync(CorfedoDbContext db, Guid tenant, Guid conversation,
        CancellationToken cancellationToken) =>
        await db.WorkspaceFiles.AsNoTracking().Where(x => x.TenantId == tenant && x.ConversationId == conversation)
            .OrderBy(x => x.Path).ThenByDescending(x => x.Version).Select(x => new ConversationFileEntry
            {
                Path = x.Path, Version = x.Version, MediaType = x.MediaType, LineCount = x.LineCount, Size = x.ByteSize, RunId = x.RunId, WrittenAt = x.CreatedAt
            }).ToListAsync(cancellationToken);

    /// <summary>A version of a path with its content, the current one by default; null when the path or version does not exist.</summary>
    public static async Task<WorkspaceFile?> ReadAsync(CorfedoDbContext db, Guid tenant, Guid conversation, string path, int? version,
        CancellationToken cancellationToken)
    {
        var versions = db.WorkspaceFiles.AsNoTracking().Where(x => x.TenantId == tenant && x.ConversationId == conversation && x.Path == path);
        return version is { } wanted ? await versions.SingleOrDefaultAsync(x => x.Version == wanted, cancellationToken)
            : await versions.OrderByDescending(x => x.Version).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>The paths an agent instance and its subagents wrote, in path order, each with the last version they wrote.</summary>
    public static async Task<IReadOnlyList<(string Path, int Version)>> WrittenByAsync(CorfedoDbContext db, Guid tenant, Guid instance,
        CancellationToken cancellationToken) =>
        [.. (await db.Database.SqlQuery<WrittenPath>($"""
            WITH RECURSIVE tree AS (
                SELECT "AgentInstanceId" FROM ai.agent_instances WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance}
                UNION ALL
                SELECT i."AgentInstanceId" FROM ai.agent_instances i JOIN tree ON i."TenantId" = {tenant} AND i."ParentInstanceId" = tree."AgentInstanceId")
            SELECT f."Path", MAX(f."Version") AS "Version" FROM ai.workspace_files f
            JOIN ai.tool_invocations t ON t."TenantId" = f."TenantId" AND t."ToolInvocationId" = f."ToolInvocationId"
            JOIN tree ON tree."AgentInstanceId" = t."AgentInstanceId"
            WHERE f."TenantId" = {tenant}
            GROUP BY f."Path" ORDER BY f."Path"
            """).ToListAsync(cancellationToken)).Select(x => (x.Path, x.Version))];

    private sealed class WrittenPath
    {
        public string Path { get; set; } = "";
        public int Version { get; set; }
    }

    /// <summary>
    /// Commits a write as the next version of its path, or returns the version the invocation already wrote at this position. Null when the
    /// run is no longer open or the invocation is not a started call of the run.
    /// </summary>
    public static async Task<FileWriteOutcome?> WriteAsync(CorfedoDbContext db, FileWrite write, DateTimeOffset now, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (InvalidPath(write.Path) is { } invalid) return Refused(FileRefusal.InvalidArgument, invalid);
        if (write.MediaType is { } mediaType && !MediaTypeShape().IsMatch(mediaType))
            return Refused(FileRefusal.InvalidArgument, "A media type is lower-case type/subtype, for example text/markdown.");
        if (write.Edits is null && write.Content is null) return Refused(FileRefusal.InvalidArgument, "A write has content.");
        if (write.Edits is not null && (write.Edits.Count == 0 || write.Edits.Any(x => string.IsNullOrEmpty(x.Old) || x.New is null)))
            return Refused(FileRefusal.InvalidArgument, "An edit has one or more replacements, each with old text that is not empty and new text.");
        var tenant = write.TenantId;
        await using var transaction = await RunTransitions.BeginAsync(db, timeout, cancellationToken);
        if (await db.WorkspaceFiles.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant && x.ToolInvocationId == write.ToolInvocationId
                && x.WritePosition == write.Position, cancellationToken) is { } earlier)
            return new()
            {
                Written = new()
                {
                    Path = earlier.Path, Version = earlier.Version, LineCount = earlier.LineCount, Size = earlier.ByteSize,
                    Unresolved = (await AnswerCitations.MatchAsync(db, tenant, earlier.ConversationId, Text(earlier.Content), MaximumCitations, cancellationToken)).Unresolved
                }
            };
        if (await StartedCallAsync(db, tenant, write.RunId, write.ToolInvocationId, cancellationToken) is not { } call) return null;
        var conversation = call.ConversationId;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai.workspaces ("WorkspaceId", "TenantId", "ConversationId", "CreatedAt") VALUES ({Guid.NewGuid()}, {tenant}, {conversation}, {now})
            ON CONFLICT ("TenantId", "ConversationId") DO NOTHING
            """, cancellationToken);
        var workspace = (await LockWorkspaceAsync(db, tenant, conversation, cancellationToken))!.Value;

        var current = await db.WorkspaceFiles.AsNoTracking().Where(x => x.TenantId == tenant && x.WorkspaceId == workspace && x.Path == write.Path)
            .OrderByDescending(x => x.Version).FirstOrDefaultAsync(cancellationToken);
        var (text, replacements, refused) = Apply(write, current);
        if (refused is not null) return new() { Refused = refused };
        var content = Encoding.UTF8.GetBytes(text);
        if (content.Length > MaximumVersionBytes)
            return Refused(FileRefusal.TooLarge, $"A file version holds at most {MaximumVersionBytes >> 20} MiB; this one would hold {content.Length >> 10} KiB. Split it into several files.");
        var others = (await db.Database.SqlQuery<long>($"""
            SELECT COALESCE(SUM(c."ByteSize"), 0)::bigint AS "Value" FROM (
                SELECT DISTINCT ON ("Path") "Path", "ByteSize" FROM ai.workspace_files
                WHERE "TenantId" = {tenant} AND "WorkspaceId" = {workspace} ORDER BY "Path", "Version" DESC) c
            WHERE c."Path" <> {write.Path}
            """).ToListAsync(cancellationToken)).Single();
        if (others + content.Length > MaximumConversationBytes)
            return Refused(FileRefusal.Full, $"The files of a conversation hold at most {MaximumConversationBytes >> 20} MiB in their current versions; write less.");

        var (resolved, unresolved) = await AnswerCitations.MatchAsync(db, tenant, conversation, text, MaximumCitations, cancellationToken);
        var file = new WorkspaceFile
        {
            TenantId = tenant, ConversationId = conversation, WorkspaceId = workspace, Path = write.Path, Version = (current?.Version ?? 0) + 1,
            MediaType = write.MediaType ?? current?.MediaType ?? MediaType(write.Path), ByteSize = content.Length, LineCount = LineCount(text),
            ContentHash = SHA256.HashData(content), Content = content, RunId = write.RunId, ToolInvocationId = write.ToolInvocationId,
            WritePosition = write.Position, CreatedAt = now
        };
        db.WorkspaceFiles.Add(file);
        foreach (var (number, citation) in resolved.Index())
            db.FileCitations.Add(new()
            {
                TenantId = tenant, ConversationId = conversation, WorkspaceId = workspace, Path = file.Path, Version = file.Version, Number = number,
                Ordinal = citation.Ordinal, StartLine = citation.Start, EndLine = citation.End
            });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // The content is not kept in the context, which a script's writes share.
        db.ChangeTracker.Clear();
        return new()
        {
            Written = new()
            {
                Path = file.Path, Version = file.Version, LineCount = file.LineCount, Size = file.ByteSize, Replacements = replacements, Unresolved = unresolved
            }
        };
    }

    /// <summary>A started tool invocation of a run that is still open: the run's conversation, and whether the main agent made the call.</summary>
    public sealed class StartedCall
    {
        public Guid ConversationId { get; set; }
        public bool Root { get; set; }
    }

    /// <summary>The started call, or null when the run is no longer open or the invocation is not a started call of the run.</summary>
    public static async Task<StartedCall?> StartedCallAsync(CorfedoDbContext db, Guid tenant, Guid run, Guid invocation, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<StartedCall>($"""
            SELECT r."ConversationId", i."ParentInvocationId" IS NULL AS "Root" FROM ai.runs r
            JOIN ai.tool_invocations t ON t."TenantId" = r."TenantId" AND t."RunId" = r."Id"
            JOIN ai.agent_instances i ON i."TenantId" = t."TenantId" AND i."AgentInstanceId" = t."AgentInstanceId"
            WHERE r."TenantId" = {tenant} AND r."Id" = {run} AND r."Outcome" IS NULL AND r."CancellationRequestedAt" IS NULL
                AND t."ToolInvocationId" = {invocation} AND t."State" = {(int)ToolInvocationState.Started}
            """).ToListAsync(cancellationToken)).SingleOrDefault();

    /// <summary>Locks the conversation's workspace row, which serializes its writes and returns; null when it has no workspace yet.</summary>
    public static async Task<Guid?> LockWorkspaceAsync(CorfedoDbContext db, Guid tenant, Guid conversation, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid>($"""
            SELECT "WorkspaceId" AS "Value" FROM ai.workspaces WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation} FOR UPDATE
            """).ToListAsync(cancellationToken)).Select(x => (Guid?)x).SingleOrDefault();

    // The text of the version a write creates from the current version, or why the write is refused: its base is not current, or an edit
    // does not apply.
    private static (string Text, int? Replacements, FileRefusal? Refusal) Apply(FileWrite write, WorkspaceFile? current)
    {
        if (write.Version is null && current is not null)
            return ("", null, FileRefusal.Of(FileRefusal.StaleVersion, $"{write.Path} exists at version {current.Version}; read it and write based on that version.", current.Version));
        if (write.Version is not null && current is null)
            return ("", null, FileRefusal.Of(FileRefusal.NotFound, $"{write.Path} does not exist; write without a version to create it."));
        if (write.Version is { } version && version != current!.Version)
            return ("", null, FileRefusal.Of(FileRefusal.StaleVersion,
                $"{write.Path} changed: its current version is {current.Version}, not {version}; read it again and write based on version {current.Version}.",
                current.Version));
        if (write.Edits is { } edits)
        {
            if (current is null) return ("", null, FileRefusal.Of(FileRefusal.InvalidArgument, "An edit names the version it is based on."));
            var edited = Edit(Text(current.Content), current.Version, edits);
            return edited.Refusal is { } refusal ? ("", null, refusal) : (edited.Text!, edited.Replacements, null);
        }
        return (write.Mode == FileWriteMode.Append && current is not null ? Text(current.Content) + write.Content : write.Content!, null, null);
    }

    // The edits applied in order, all or none: each old text occurs once, or at least once with ReplaceAll.
    private static (string? Text, int Replacements, FileRefusal? Refusal) Edit(string text, int version, IReadOnlyList<FileEdit> edits)
    {
        var replacements = 0;
        foreach (var (index, edit) in edits.Index())
        {
            var count = Occurrences(text, edit.Old);
            var which = edits.Count == 1 ? "The old text" : $"The old text of edit {index + 1}";
            if (count == 0)
                return (null, 0, FileRefusal.Of(FileRefusal.EditNotFound, $"{which} is not in version {version}{(index > 0 ? " after the edits before it" : "")}; read the file and copy the text exactly. No edit was applied."));
            if (count > 1 && !edit.ReplaceAll)
                return (null, 0, FileRefusal.Of(FileRefusal.EditAmbiguous, $"{which} occurs {count} times; include more of the surrounding text, or set replace_all to replace every occurrence. No edit was applied."));
            text = text.Replace(edit.Old, edit.New, StringComparison.Ordinal);
            replacements += count;
        }
        return (text, replacements, null);
    }

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    private static FileWriteOutcome Refused(string code, string message, int? current = null) => new() { Refused = FileRefusal.Of(code, message, current) };

    // The current version of each path of the conversation.
    private static IQueryable<WorkspaceFile> Current(CorfedoDbContext db, Guid tenant, Guid conversation) =>
        db.WorkspaceFiles.AsNoTracking().Where(x => x.TenantId == tenant && x.ConversationId == conversation
            && x.Version == db.WorkspaceFiles.Where(y => y.TenantId == x.TenantId && y.WorkspaceId == x.WorkspaceId && y.Path == x.Path).Max(y => y.Version));
}
