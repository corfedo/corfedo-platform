using System.Text;
using Corfedo.Ai.Conversations;
using Corfedo.Ai.Files;
using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Scripting.Results;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Tools;
using Corfedo.Tools.Records;

namespace Corfedo.Ai.Scripting.Calls;

/// <summary>
/// The conversation's files as one script reaches them through <c>files</c>: the same operations, arguments and rules as the file tools, on the
/// script role's own database context, one operation at a time. A write takes its position in the run_script invocation when the script makes
/// it, so a script that runs again after recovery gets back the versions it wrote. Refs in written text become citation keys before the write:
/// their items are assigned evidence as a direct result's are, and the items of committed versions are reported with the script's evidence.
/// </summary>
internal sealed class ScriptFiles(CorfedoDbContext db, Guid tenant, Guid run, Guid invocation, AgentScriptFiles access, TimeProvider time,
    CancellationToken cancellationToken)
{
    /// <summary>What a file operation's name starts with in the call summary and the records (<c>files.read</c>).</summary>
    public const string Prefix = "files.";

    // The lock and statement timeout of a file write or evidence assignment, fixed like the other transactions outside the executor.
    private static readonly TimeSpan TransactionTimeout = TimeSpan.FromSeconds(5);

    private static readonly (string Name, Type Record, bool Writes)[] Operations =
    [
        ("list", typeof(FilesListResult), false), ("read", typeof(FilesReadResult), false), ("write", typeof(FilesWriteResult), true),
        ("edit", typeof(FilesWriteResult), true)
    ];

    private readonly SemaphoreSlim _database = new(1);
    private readonly List<ToolItem> _items = [];
    private int _writes;

    /// <summary>The record type of a file operation's result, by its name in the script (<c>files.read</c>).</summary>
    public static Type? Record(string name) =>
        name.StartsWith(Prefix, StringComparison.Ordinal) ? Operations.FirstOrDefault(x => x.Name == name[Prefix.Length..]).Record : null;

    /// <summary>The TypeScript declarations of the operations the access allows, or null without files.</summary>
    public static string? Declarations(AgentScriptFiles access) => access switch
    {
        AgentScriptFiles.None => null,
        _ => RecordDeclarations.TypeScript("Files", Operations.Where(x => access == AgentScriptFiles.Write || !x.Writes).Select(x => (x.Name, x.Record)))
    };

    /// <summary>The items whose refs went into versions the script committed, each once, in order of first write.</summary>
    public IReadOnlyList<ToolItem> Items
    {
        get { lock (_items) return [.. _items]; }
    }

    /// <summary>Waits until no operation uses the database context.</summary>
    public async Task DrainAsync()
    {
        await _database.WaitAsync(CancellationToken.None);
        _database.Release();
    }

    public async Task<(string? Value, ToolFailure? Failure)> RunAsync(string operation, string arguments, ScriptCalls calls)
    {
        // A write's position is taken when the script makes it, before it waits for the database.
        var position = operation is "write" or "edit" ? Interlocked.Increment(ref _writes) - 1 : -1;
        if (position >= 0 && access != AgentScriptFiles.Write)
            return (null, ToolFailure.Of(FailureCode.InvalidArgument, "This run cannot write files; files.list and files.read read them."));
        await _database.WaitAsync(cancellationToken);
        try
        {
            switch (operation)
            {
                case "list":
                {
                    var list = ToolArguments.Read<FilesListArguments>(arguments);
                    var page = list.Page ?? 1;
                    if (await ConversationFiles.ConversationAsync(db, tenant, run, cancellationToken) is not { } conversation) return Closed();
                    var (files, total) = await ConversationFiles.ListAsync(db, tenant, conversation, list.Path, (page - 1) * FileTools.PageSize, FileTools.PageSize,
                        cancellationToken);
                    return (Value(FileResults.ListRecord(files, total, page)), null);
                }
                case "read":
                {
                    var read = ToolArguments.Read<FilesReadArguments>(arguments);
                    if (read.EndLine < read.StartLine) return (null, ToolFailure.Of(FailureCode.InvalidArgument, "end_line must not be before start_line."));
                    if (await ConversationFiles.ConversationAsync(db, tenant, run, cancellationToken) is not { } conversation) return Closed();
                    if (await ConversationFiles.ReadAsync(db, tenant, conversation, read.Path, read.Version, cancellationToken) is not { } file)
                        return (null, FileResults.NotFound(read.Path, read.Version));
                    return (Value(FileResults.ReadRecord(file, FileResults.Cut(ConversationFiles.Text(file.Content), file.LineCount, read.StartLine, read.EndLine))), null);
                }
                case "write":
                {
                    var write = ToolArguments.Read<FilesWriteArguments>(arguments);
                    var cited = await CitedAsync([write.Content], calls);
                    if (cited is null) return Closed();
                    return await WriteAsync(new()
                    {
                        TenantId = tenant, RunId = run, ToolInvocationId = invocation, Position = position, Path = write.Path, Version = write.Version,
                        Content = cited.Value.Texts[0], Mode = write.Mode ?? FileWriteMode.Replace, MediaType = write.MediaType
                    }, cited.Value.Items);
                }
                case "edit":
                {
                    var edit = ToolArguments.Read<FilesEditArguments>(arguments);
                    var cited = await CitedAsync([.. edit.Edits.Select(x => x.New)], calls);
                    if (cited is null) return Closed();
                    return await WriteAsync(new()
                    {
                        TenantId = tenant, RunId = run, ToolInvocationId = invocation, Position = position, Path = edit.Path, Version = edit.Version,
                        Edits = [.. edit.Edits.Select((x, i) => FileTools.Replacement(x) with { New = cited.Value.Texts[i] })]
                    }, cited.Value.Items);
                }
                default:
                    return (null, ToolFailure.Of(FailureCode.InvalidArgument, "files has list, read, write and edit."));
            }
        }
        catch (OperationFailure failure) { return (null, ToolFailures.Of(failure)); }
        finally { _database.Release(); }
    }

    private async Task<(string? Value, ToolFailure? Failure)> WriteAsync(FileWrite write, IReadOnlyList<ToolItem> items)
    {
        switch (await ConversationFiles.WriteAsync(db, write, time.GetUtcNow(), TransactionTimeout, cancellationToken))
        {
            case null: return Closed();
            case { Refused: { } refusal }: return (null, FileResults.Failure(refusal));
            case { Written: { } written }:
                lock (_items) _items.AddRange(items.Where(x => !_items.Contains(x)));
                return (Value(FileResults.WrittenRecord(written)), null);
            default: throw new InvalidOperationException("A file write has an outcome.");
        }
    }

    // The texts with each ref replaced by its item's citation key, and the items they named; null when the run is no longer open.
    private async Task<(IReadOnlyList<string> Texts, IReadOnlyList<ToolItem> Items)?> CitedAsync(IReadOnlyList<string> texts, ScriptCalls calls)
    {
        var contents = texts.Select(x => ScriptResults.Refs(x, calls)).ToArray();
        ToolItem[] items = [.. contents.SelectMany(x => x.Items).Distinct()];
        if (items.Length == 0) return (texts, []);
        if (await EvidenceAssignment.AssignAsync(db, TransactionTimeout, tenant, run, [.. items.Select(EvidenceIdentity.Of)],
                cancellationToken) is not { } ordinals)
            return null;
        db.ChangeTracker.Clear();
        var keys = items.Select((x, i) => (x, EvidenceAssignment.Key(ordinals[i]))).ToDictionary(x => x.x, x => x.Item2);
        return ([.. contents.Select(content =>
        {
            var text = new StringBuilder(content.Content.Length + content.Citations.Count * 4);
            var copied = 0;
            foreach (var (offset, item) in content.Citations)
            {
                text.Append(content.Content, copied, offset - copied).Append(keys[content.Items[item]]);
                copied = offset;
            }
            return text.Append(content.Content, copied, content.Content.Length - copied).ToString();
        })], items);
    }

    private static (string?, ToolFailure?) Closed() => (null, ToolFailure.Of(FailureCode.Unavailable, "The run is no longer open."));

    private static string Value(object record) => "{\"value\":" + RecordDeclarations.Serialize(record) + "}";
}
