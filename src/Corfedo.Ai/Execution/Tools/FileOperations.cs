using Corfedo.Ai.Files;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Execution.Tools;

/// <summary>Writes a file of a run's conversation for a file tool call of the executor; see <see cref="ConversationFiles"/>.</summary>
[Operation("ai.files.write", PlatformRole.AiExecutor)]
public sealed record WriteConversationFile : ITenantSystemOperation<FileWriteOutcome?>
{
    public Guid TenantId => Write.TenantId;
    public required FileWrite Write { get; init; }
    public override string ToString() => $"WriteConversationFile {{ RunId = {Write.RunId}, ToolInvocationId = {Write.ToolInvocationId} }}";
}

public sealed class WriteConversationFileHandler(CorfedoDbContext db, AgentExecutionOptions options, TimeProvider time)
    : IOperationHandler<WriteConversationFile, FileWriteOutcome?>
{
    public async ValueTask<FileWriteOutcome?> Handle(WriteConversationFile request, CancellationToken cancellationToken) =>
        await ConversationFiles.WriteAsync(db, request.Write, time.GetUtcNow(), options.TransactionTimeout, cancellationToken);
}

/// <summary>A page of the current files of a run's conversation under a path prefix, in path order, and their number.</summary>
[Operation("ai.files.list", PlatformRole.AiExecutor)]
public sealed record ListConversationFiles : ITenantSystemOperation<ConversationFilePage>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
    public string? Prefix { get; init; }
    public required int Skip { get; init; }
    public required int Take { get; init; }
}

public sealed record ConversationFilePage
{
    public required IReadOnlyList<ConversationFileEntry> Files { get; init; }
    public required int Total { get; init; }
}

public sealed class ListConversationFilesHandler(CorfedoDbContext db) : IOperationHandler<ListConversationFiles, ConversationFilePage>
{
    public async ValueTask<ConversationFilePage> Handle(ListConversationFiles request, CancellationToken cancellationToken)
    {
        if (await ConversationFiles.ConversationAsync(db, request.TenantId, request.RunId, cancellationToken) is not { } conversation)
            return new() { Files = [], Total = 0 };
        var (files, total) = await ConversationFiles.ListAsync(db, request.TenantId, conversation, request.Prefix, request.Skip, request.Take, cancellationToken);
        return new() { Files = files, Total = total };
    }
}

/// <summary>A version of a file of a run's conversation with its content, the current one by default; null when it does not exist.</summary>
[Operation("ai.files.read", PlatformRole.AiExecutor)]
public sealed record ReadConversationFile : ITenantSystemOperation<WorkspaceFile?>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
    public required string Path { get; init; }
    public int? Version { get; init; }
}

public sealed class ReadConversationFileHandler(CorfedoDbContext db) : IOperationHandler<ReadConversationFile, WorkspaceFile?>
{
    public async ValueTask<WorkspaceFile?> Handle(ReadConversationFile request, CancellationToken cancellationToken) =>
        await ConversationFiles.ConversationAsync(db, request.TenantId, request.RunId, cancellationToken) is { } conversation
            ? await ConversationFiles.ReadAsync(db, request.TenantId, conversation, request.Path, request.Version, cancellationToken)
            : null;
}
