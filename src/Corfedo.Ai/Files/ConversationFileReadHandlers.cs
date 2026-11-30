using System.Runtime.CompilerServices;
using Corfedo.Ai.Runs;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Files;

/// <summary>The files of one of the actor's active conversations, every version, and the message of the run that wrote each.</summary>
public sealed class ListAiConversationFilesHandler(CorfedoDbContext db, ICurrentActor actor, RunProvenance provenance)
    : IOperationHandler<ListAiConversationFilesRequest, ListAiConversationFilesResponse>
{
    public async ValueTask<ListAiConversationFilesResponse> Handle(ListAiConversationFilesRequest request, CancellationToken cancellationToken)
    {
        var conversation = await ConversationFileAccess.RequireAsync(db, actor, provenance, request.ConversationId, cancellationToken);
        var versions = await ConversationFiles.VersionsAsync(db, conversation.TenantId, conversation.ConversationId, cancellationToken);
        Guid[] runs = [.. versions.Where(x => x.RunId is not null).Select(x => x.RunId!.Value).Distinct()];
        var messages = await (from run in db.AgentRuns.AsNoTracking()
                              join message in db.ConversationMessages.AsNoTracking() on run.MessageId equals message.MessageId
                              where runs.Contains(run.Id)
                              select new { run.Id, message.Ordinal }).ToDictionaryAsync(x => x.Id, x => x.Ordinal, cancellationToken);
        return new()
        {
            Files = [.. versions.GroupBy(x => x.Path).Select(x => new AiConversationFile
            {
                Path = x.Key,
                Versions = [.. x.Select(version => new AiConversationFileVersion
                {
                    Version = version.Version, MediaType = version.MediaType, Size = version.Size, LineCount = version.LineCount, WrittenAt = version.WrittenAt,
                    RunId = version.RunId, MessageOrdinal = version.RunId is { } run ? messages.GetValueOrDefault(run) : null
                })]
            })]
        };
    }
}

/// <summary>A version of a file of one of the actor's active conversations, in chunks.</summary>
public sealed class ReadAiConversationFileHandler(CorfedoDbContext db, ICurrentActor actor, RunProvenance provenance)
    : IStreamOperationHandler<ReadAiConversationFileRequest, ReadAiConversationFileItem>
{
    public async IAsyncEnumerable<ReadAiConversationFileItem> Handle(ReadAiConversationFileRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var conversation = await ConversationFileAccess.RequireAsync(db, actor, provenance, request.ConversationId, cancellationToken);
        var file = await ConversationFiles.ReadAsync(db, conversation.TenantId, conversation.ConversationId, request.Path, request.Version, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The file version does not exist.");
        var offset = 0;
        do
        {
            var length = Math.Min(ReadAiConversationFileRequest.ChunkBytes, file.Content.Length - offset);
            yield return new()
            {
                Data = file.Content[offset..(offset + length)], MediaType = offset == 0 ? file.MediaType : null, Size = offset == 0 ? file.ByteSize : null
            };
            offset += length;
        }
        while (offset < file.Content.Length);
    }
}

internal static class ConversationFileAccess
{
    /// <summary>The conversation when it is the actor's, active and visible to the invocation's channel; not found otherwise.</summary>
    public static async Task<Conversation> RequireAsync(CorfedoDbContext db, ICurrentActor actor, RunProvenance provenance, Guid id,
        CancellationToken cancellationToken)
    {
        var conversation = await db.Conversations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConversationId == id && x.OwnerActorId == actor.ActorId && x.State == ConversationState.Active, cancellationToken);
        return conversation is not null && provenance.MaySee(conversation) ? conversation
            : throw new OperationFailure(FailureCode.NotFound, "The conversation does not exist.");
    }
}
