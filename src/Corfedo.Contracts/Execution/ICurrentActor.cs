namespace Corfedo.Contracts.Execution;

public interface ICurrentActor
{
    Guid ActorId { get; }
    Guid TenantId { get; }
}
