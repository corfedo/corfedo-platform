using Corfedo.Ai.Files;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;

namespace Corfedo.Ai.Execution.Tools;

/// <summary>Returns a file version of a run's conversation as an artifact for a return_artifact call; see <see cref="ConversationArtifacts"/>.</summary>
[Operation("ai.artifacts.return", PlatformRole.AiExecutor)]
public sealed record ReturnConversationArtifact : ITenantSystemOperation<ArtifactReturnOutcome?>
{
    public Guid TenantId => Return.TenantId;
    public required ArtifactReturn Return { get; init; }
    public override string ToString() => $"ReturnConversationArtifact {{ RunId = {Return.RunId}, ToolInvocationId = {Return.ToolInvocationId} }}";
}

public sealed class ReturnConversationArtifactHandler(CorfedoDbContext db, AgentExecutionOptions options, TimeProvider time)
    : IOperationHandler<ReturnConversationArtifact, ArtifactReturnOutcome?>
{
    public async ValueTask<ArtifactReturnOutcome?> Handle(ReturnConversationArtifact request, CancellationToken cancellationToken) =>
        await ConversationArtifacts.ReturnAsync(db, request.Return, time.GetUtcNow(), options.TransactionTimeout, cancellationToken);
}
