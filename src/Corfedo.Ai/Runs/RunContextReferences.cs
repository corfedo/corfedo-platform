using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs;

/// <summary>
/// A message's context references as stored and as read, and their check at each start and retry: a reference to a repository needs current
/// read access to it (security read for a finding, code read otherwise) and, with Only selected sources, a selected repository; a quote or
/// diagram node comes from a message or a run of the same conversation, which is the actor's own.
/// </summary>
public sealed class RunContextReferences(CorfedoDbContext db, IApplicationAccess access)
{
    internal async Task CheckAsync(Guid actor, Guid? conversation, IReadOnlyList<MessageContextReference> references,
        IReadOnlyList<(long Id, string Name)>? selected, AiSourceMode mode, CancellationToken cancellationToken)
    {
        long[] code = [.. references.Where(x => x.RepositoryId is not null && x.Kind != ContextReferenceKind.Finding).Select(x => x.RepositoryId!.Value).Distinct()];
        long[] security = [.. references.Where(x => x.Kind == ContextReferenceKind.Finding).Select(x => x.RepositoryId!.Value).Distinct()];
        if ((code.Length != 0
                && await access.Repositories(RepositoryPermissions.CodeRead).CountAsync(x => code.Contains(x.RepositoryId), cancellationToken)
                    != code.Length)
            || (security.Length != 0
                && await access.Repositories(RepositoryPermissions.SecurityRead).CountAsync(x => security.Contains(x.RepositoryId), cancellationToken)
                    != security.Length))
            throw new OperationFailure(FailureCode.NotFound, "A context reference names a repository that does not exist or is not readable.");
        if (mode == AiSourceMode.Only && selected is not null && code.Concat(security).Any(id => !selected.Any(x => x.Id == id)))
            throw new OperationFailure(FailureCode.InvalidArgument, "A context reference names a repository outside the selected sources.");

        Guid[] messages = [.. references.Where(x => x.MessageId is not null).Select(x => x.MessageId!.Value).Distinct()];
        Guid[] runs = [.. references.Where(x => x.RunId is not null).Select(x => x.RunId!.Value).Distinct()];
        if (messages.Length + runs.Length == 0) return;
        if (conversation is not { } id
            || await db.ConversationMessages.CountAsync(x => x.ConversationId == id && x.AuthorActorId == actor && messages.Contains(x.MessageId), cancellationToken)
            != messages.Length
            || await db.AgentRuns.CountAsync(x => x.ConversationId == id && x.EffectiveActorId == actor && runs.Contains(x.Id), cancellationToken) != runs.Length)
            throw new OperationFailure(FailureCode.NotFound, "A quoted message or answer is not part of this conversation.");
    }

    public static MessageContextReference Store(AiContextReference x) => new()
    {
        Kind = (ContextReferenceKind)x.Kind, RepositoryId = x.RepositoryId, Revision = x.Revision, Path = x.Path, StartLine = x.StartLine, EndLine = x.EndLine,
        SymbolOrdinal = x.SymbolOrdinal, Label = x.Label, Text = x.Text, MessageId = x.MessageId, RunId = x.RunId, Title = x.Title,
        CaseSensitive = x.CaseSensitive, FindingId = x.FindingId, AdvisoryId = x.AdvisoryId,
        Ecosystem = (DependencyEcosystem?)x.Ecosystem, PackageName = x.PackageName, Version = x.Version
    };

    public static AiContextReference Read(MessageContextReference x) => new()
    {
        Kind = (AiContextReferenceKind)x.Kind, RepositoryId = x.RepositoryId, Revision = x.Revision, Path = x.Path, StartLine = x.StartLine, EndLine = x.EndLine,
        SymbolOrdinal = x.SymbolOrdinal, Label = x.Label, Text = x.Text, MessageId = x.MessageId, RunId = x.RunId, Title = x.Title,
        CaseSensitive = x.CaseSensitive, FindingId = x.FindingId, AdvisoryId = x.AdvisoryId,
        Ecosystem = (Contracts.Dependencies.DependencyEcosystem?)x.Ecosystem, PackageName = x.PackageName, Version = x.Version
    };
}
