using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Fleet.Health;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Work;

namespace Corfedo.Features.Fleet.NodeChanges;

/// <summary>The arguments of a node's change job: the node whose affected work it wakes.</summary>
public sealed record WakeChangedNode
{
    public required string NodeId { get; init; }
}

/// <summary>
/// A node change as Control's job, with the node as its subject. Every structural change of a node requests it in its own transaction
/// (<see cref="RecordAsync"/>, <see cref="RequestAsync"/>); a request while the job runs becomes its follow-up, so the changes of one run are
/// covered by one more. The operator command process stores the definition without Control's host defaults, so the policy sets every value
/// those defaults would supply.
/// </summary>
public static class NodeChangeWork
{
    public const string NodeSubject = "engine-node";

    public static readonly JobDefinition<WakeChangedNode> Definition = JobDefinition.Create<WakeChangedNode>("fleet.node-change", subject: NodeSubject,
        policy: new()
        {
            Attempts = 5, Backoff = Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5)),
            RunHistory = true, Retention = TimeSpan.FromDays(1), RunHistoryRetention = TimeSpan.FromDays(30)
        });

    /// <summary>
    /// Advances the node's authority, records the change in the change feed and requests the node's change job in the context's open
    /// transaction. A change Gateways must see calls this; heartbeat and readiness-time renewal do not, and neither do the operator's
    /// drain and resume, which call <see cref="RequestAsync"/> alone.
    /// </summary>
    public static async Task RecordAsync(CorfedoDbContext db, JobOperations jobs, EngineNode node, CancellationToken cancellationToken)
    {
        node.AuthorityRevision = checked(node.AuthorityRevision + 1);
        ChangeFeed.Record(db, ChangeKind.Node, null, node.NodeId, node.AuthorityRevision);
        await RequestAsync(db, jobs, node.NodeId, cancellationToken);
    }

    /// <summary>
    /// Requests the change job of <paramref name="nodeId"/> in the context's open transaction, without a change feed row: the affected
    /// repositories are reconciled, and Gateways recapture no route.
    /// </summary>
    public static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, string nodeId, CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new() { NodeId = nodeId },
            options: new() { Subject = Subject.Of(NodeSubject, nodeId) }, cancellationToken: cancellationToken);
}

/// <summary>
/// Wakes the node's affected work, then reassesses the node's health and routability. A reassessment that changes the node requests the job
/// again; the next run changes nothing. A retried run wakes the work again, which only requests its evaluations once more.
/// </summary>
public sealed class NodeChangeExecutor(OperationInvoker destination) : IJobHandler<WakeChangedNode>
{
    public async ValueTask<JobDisposition> RunAsync(WakeChangedNode args, JobRun run, CancellationToken cancellationToken)
    {
        await ApplyAsync(args.NodeId, destination, cancellationToken);
        return JobResult.Completed;
    }

    /// <summary>Wakes the node's affected work and reassesses the node.</summary>
    internal static async Task ApplyAsync(string nodeId, OperationInvoker destination, CancellationToken cancellationToken)
    {
        await WakeNodeWorkAsync(nodeId, destination, cancellationToken);
        await destination.InvokeSystemAsync(new AssessNodeHealth { NodeId = nodeId }, cancellationToken: cancellationToken);
    }

    /// <summary>Wakes the node's affected work in bounded pages, one invocation and one statement per page.</summary>
    internal static async Task WakeNodeWorkAsync(string nodeId, OperationInvoker destination, CancellationToken cancellationToken)
    {
        var after = 0L;
        do after = await destination.InvokeSystemAsync(new WakeNodeRepositories { NodeId = nodeId, AfterRepositoryId = after }, cancellationToken: cancellationToken);
        while (after != 0);
    }
}
