using Corfedo.Work;

namespace Corfedo.Ai.Execution.Leases;

/// <summary>
/// The identity an executor writes an agent instance under: the Corfedo Work lease of its claim. Every claim increments the lease epoch,
/// which attempts, model calls and journal events record as their execution version.
/// </summary>
public sealed record AgentFence
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
    public required Lease<Guid> Lease { get; init; }
    public required int AttemptNumber { get; init; }
    public Guid AgentInstanceId => Lease.Key;
    public long ExecutionVersion => Lease.Epoch;
    public override string ToString() =>
        $"AgentFence {{ TenantId = {TenantId}, RunId = {RunId}, AgentInstanceId = {AgentInstanceId}, ExecutionVersion = {ExecutionVersion}, AttemptNumber = {AttemptNumber} }}";
}
