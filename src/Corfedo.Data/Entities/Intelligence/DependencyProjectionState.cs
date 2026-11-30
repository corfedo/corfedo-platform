namespace Corfedo.Data.Entities.Intelligence;

public enum ProjectionProcessingState { Pending, Applied, Failed }
public sealed class DependencyProjectionState
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid DesiredBuildId { get; set; }
    public Guid? AppliedBuildId { get; set; }
    public ProjectionProcessingState ProcessingState { get; set; }
    public string? LastError { get; set; }
}
