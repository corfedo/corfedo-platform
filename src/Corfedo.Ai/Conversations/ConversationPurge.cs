using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;

namespace Corfedo.Ai.Conversations;

public sealed record ConversationPurgeCandidate
{
    public required Guid TenantId { get; init; }
    public required Guid ConversationId { get; init; }
}

/// <summary>
/// Finds deleted conversations that are ready for purging, across tenants, at most <see cref="Limit"/> per scan: every run has its outcome and
/// no executor holds a valid lease on one of their agent instances. A holder whose lease expired can no longer write.
/// </summary>
[Operation("ai.conversations.scan_purge", PlatformRole.AiApi)]
public sealed record ScanConversationPurge : IInstallationOperation<ConversationPurgeCandidate[]>;

public sealed class ScanConversationPurgeHandler(CorfedoDbContext db) : IOperationHandler<ScanConversationPurge, ConversationPurgeCandidate[]>
{
    public const int Limit = 100;

    public async ValueTask<ConversationPurgeCandidate[]> Handle(ScanConversationPurge request, CancellationToken cancellationToken) =>
        // Reviewed cross-tenant scan: each conversation is purged in its own tenant-bound invocation that rechecks its predicate.
        [.. await db.Database.SqlQuery<ConversationPurgeCandidate>($"""
            SELECT c."TenantId", c."ConversationId" FROM ai.conversations c
            WHERE c."State" = {(int)ConversationState.Deleted}
                AND NOT EXISTS (SELECT 1 FROM ai.runs r WHERE r."TenantId" = c."TenantId" AND r."ConversationId" = c."ConversationId" AND (r."Outcome" IS NULL
                    OR EXISTS (SELECT 1 FROM ai.agent_instances i WHERE i."TenantId" = r."TenantId" AND i."RunId" = r."Id" AND i."LeaseExpiresAt" > clock_timestamp())))
            ORDER BY c."LastActivityAt" LIMIT {Limit}
            """).ToListAsync(cancellationToken)];
}

/// <summary>
/// Purges a deleted conversation: the conversation and every record of its runs. Prompt and tool definitions that only
/// its runs used are deleted too; a run start that holds one of them keeps it. Audit entries and the monthly spend counters stay, and so do
/// other areas' records that refer to the conversation by ID, which those areas handle on <see cref="Corfedo.Contracts.Ai.ConversationDeleted"/>.
/// Returns whether the conversation was purged.
/// </summary>
[Operation("ai.conversations.purge", PlatformRole.AiApi)]
public sealed record PurgeConversation : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid ConversationId { get; init; }
}

public sealed class PurgeConversationHandler(CorfedoDbContext db) : IOperationHandler<PurgeConversation, bool>
{
    private static readonly TimeSpan TransactionTimeout = TimeSpan.FromMinutes(1);

    public async ValueTask<bool> Handle(PurgeConversation request, CancellationToken cancellationToken)
    {
        var (tenant, conversation) = (request.TenantId, request.ConversationId);
        await using var transaction = await RunTransitions.BeginAsync(db, TransactionTimeout, cancellationToken);
        // The predicate stays true once it holds: a deleted conversation starts no runs, the instances of an ended run are not due, so they are
        // not claimed again, and a lease that ended or expired cannot be renewed. The row lock makes a concurrent purge find nothing.
        var ready = await db.Database.SqlQuery<Guid>($"""
            SELECT c."ConversationId" AS "Value" FROM ai.conversations c
            WHERE c."TenantId" = {tenant} AND c."ConversationId" = {conversation} AND c."State" = {(int)ConversationState.Deleted}
                AND NOT EXISTS (SELECT 1 FROM ai.runs r WHERE r."TenantId" = c."TenantId" AND r."ConversationId" = c."ConversationId" AND (r."Outcome" IS NULL
                    OR EXISTS (SELECT 1 FROM ai.agent_instances i WHERE i."TenantId" = r."TenantId" AND i."RunId" = r."Id" AND i."LeaseExpiresAt" > clock_timestamp())))
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (ready.Count == 0) return false;
        var prompts = await db.Database.SqlQuery<byte[]>($"""
            SELECT DISTINCT p."PromptHash" AS "Value" FROM ai.run_prompts p JOIN ai.runs r ON r."TenantId" = p."TenantId" AND r."Id" = p."RunId"
            WHERE r."TenantId" = {tenant} AND r."ConversationId" = {conversation}
            """).ToListAsync(cancellationToken);
        var tools = await db.Database.SqlQuery<byte[]>($"""
            SELECT DISTINCT t."ToolDefinitionHash" AS "Value" FROM ai.run_tools t JOIN ai.runs r ON r."TenantId" = t."TenantId" AND r."Id" = t."RunId"
            WHERE r."TenantId" = {tenant} AND r."ConversationId" = {conversation}
            """).ToListAsync(cancellationToken);
        // One statement, because agent instances and tool invocations refer to each other: restrict checks run once it has deleted both.
        await db.Database.ExecuteSqlAsync($"""
            WITH runs AS (SELECT "Id" FROM ai.runs WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            file_citations AS (DELETE FROM ai.file_citations WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            artifacts AS (DELETE FROM ai.artifacts WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            workspace_files AS (DELETE FROM ai.workspace_files WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            workspaces AS (DELETE FROM ai.workspaces WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            evidence_citations AS (DELETE FROM ai.evidence_citations WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            evidence_occurrences AS (DELETE FROM ai.evidence_occurrences WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            evidence AS (DELETE FROM ai.evidence WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            transcript AS (DELETE FROM ai.transcript WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            waits AS (DELETE FROM ai.waits WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            model_calls AS (DELETE FROM ai.model_calls WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            attempts AS (DELETE FROM ai.attempts WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            tool_invocations AS (DELETE FROM ai.tool_invocations WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            agent_instances AS (DELETE FROM ai.agent_instances WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            events AS (DELETE FROM ai.events WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            run_prompts AS (DELETE FROM ai.run_prompts WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            run_tools AS (DELETE FROM ai.run_tools WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            run_compositions AS (DELETE FROM ai.run_compositions WHERE "TenantId" = {tenant} AND "RunId" IN (SELECT "Id" FROM runs)),
            deleted_runs AS (DELETE FROM ai.runs WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}),
            messages AS (DELETE FROM ai.messages WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation})
            DELETE FROM ai.conversations WHERE "TenantId" = {tenant} AND "ConversationId" = {conversation}
            """, cancellationToken);
        // A run start holds a key share lock on each definition it stores until it commits its reference, so these skip it.
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM ai.prompt_definitions WHERE ctid IN (SELECT d.ctid FROM ai.prompt_definitions d
                WHERE d."TenantId" = {tenant} AND d."Hash" = ANY({prompts.ToArray()})
                    AND NOT EXISTS (SELECT 1 FROM ai.run_prompts p WHERE p."TenantId" = d."TenantId" AND p."PromptHash" = d."Hash")
                FOR UPDATE SKIP LOCKED)
            """, cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM ai.tool_definitions WHERE ctid IN (SELECT d.ctid FROM ai.tool_definitions d
                WHERE d."TenantId" = {tenant} AND d."Hash" = ANY({tools.ToArray()})
                    AND NOT EXISTS (SELECT 1 FROM ai.run_tools t WHERE t."TenantId" = d."TenantId" AND t."ToolDefinitionHash" = d."Hash")
                FOR UPDATE SKIP LOCKED)
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

public sealed record PurgeDeletedConversations;

/// <summary>The AI API's purge of deleted conversations, every <see cref="Interval"/> across its replicas.</summary>
public static class ConversationPurgeSweep
{
    public static readonly JobDefinition<PurgeDeletedConversations> Definition = JobDefinition.Create<PurgeDeletedConversations>("ai.conversation-purge");

    // Part of the stored recurrence: a change takes a new definition revision.
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
}

/// <summary>Purges deleted conversations that are ready, each in its tenant; a run scans again until it has caught up.</summary>
public sealed class ConversationPurgeExecutor(Corfedo.Runtime.Execution.OperationInvoker invoker) : IJobHandler<PurgeDeletedConversations>
{
    public async ValueTask<JobDisposition> RunAsync(PurgeDeletedConversations args, JobRun run, CancellationToken cancellationToken)
    {
        // A full scan is followed by another, as long as it purged anything.
        ConversationPurgeCandidate[] candidates;
        int purged;
        do
        {
            candidates = await invoker.InvokeSystemAsync(new ScanConversationPurge(), cancellationToken: cancellationToken);
            purged = 0;
            foreach (var candidate in candidates)
                if (await invoker.InvokeSystemAsync(new PurgeConversation { TenantId = candidate.TenantId, ConversationId = candidate.ConversationId }, cancellationToken))
                    purged++;
        }
        while (candidates.Length == ScanConversationPurgeHandler.Limit && purged > 0);
        return JobResult.Completed;
    }
}
