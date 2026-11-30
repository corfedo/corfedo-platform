using Corfedo.Ai.Runs;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Files;

/// <summary>
/// The return of a file version of a run's conversation as an artifact by a tool invocation of the run's main agent: the current version
/// unless <see cref="Version"/> names one, named <see cref="Name"/> or the file name.
/// </summary>
public sealed record ArtifactReturn
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
    public required Guid ToolInvocationId { get; init; }
    public required string Path { get; init; }
    public int? Version { get; init; }
    public string? Name { get; init; }
    public required ArtifactFormat Format { get; init; }
}

/// <summary>A returned artifact and the file version it shows.</summary>
public sealed record ArtifactReturned
{
    public required Guid ArtifactId { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required int Version { get; init; }
    public required string MediaType { get; init; }
    public required long Size { get; init; }
}

/// <summary>A return's outcome: the artifact, a refusal, or neither when the run is no longer open or the invocation not started.</summary>
public sealed record ArtifactReturnOutcome
{
    public ArtifactReturned? Returned { get; init; }
    public FileRefusal? Refused { get; init; }
}

/// <summary>
/// The artifacts of a conversation: file versions its runs returned to the user, each shown in the message of the run that returned it.
/// Artifacts have no versions; a file returned again by a later run is a new artifact, and the earlier one keeps showing its version. A run
/// returns a file version once, and an invocation that runs again gets back the artifact it returned. Only the main agent returns artifacts:
/// a subagent's answer goes to the main agent, which reviews it first. Returns serialize with the conversation's writes on its workspace row.
/// </summary>
internal static class ConversationArtifacts
{
    /// <summary>The artifacts runs returned, by run, in the order they were returned.</summary>
    public static async Task<ILookup<Guid, ArtifactReturned>> ReadAsync(CorfedoDbContext db, IReadOnlyCollection<Guid> runs, CancellationToken cancellationToken) =>
        (await Shown(db, db.AgentArtifacts.AsNoTracking().Where(x => runs.Contains(x.RunId))).ToListAsync(cancellationToken))
        .ToLookup(x => x.RunId, x => x.Artifact);

    /// <summary>
    /// Records the artifact of a return, or returns the one the invocation returned before or the run returned for the same version. Null when
    /// the run is no longer open or the invocation is not a started call of the run.
    /// </summary>
    public static async Task<ArtifactReturnOutcome?> ReturnAsync(CorfedoDbContext db, ArtifactReturn request, DateTimeOffset now, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (ConversationFiles.InvalidPath(request.Path) is { } invalid) return Refused(FileRefusal.InvalidArgument, invalid);
        var name = request.Name?.Trim() ?? request.Path[(request.Path.LastIndexOf('/') + 1)..];
        if (name.Length is 0 or > AgentArtifact.MaximumNameLength || name.Any(char.IsControl))
            return Refused(FileRefusal.InvalidArgument, $"An artifact's name has 1–{AgentArtifact.MaximumNameLength} characters and no control characters.");
        var tenant = request.TenantId;
        await using var transaction = await RunTransitions.BeginAsync(db, timeout, cancellationToken);
        var artifacts = db.AgentArtifacts.AsNoTracking().Where(x => x.TenantId == tenant);
        if (await ReturnedAsync(db, artifacts.Where(x => x.ToolInvocationId == request.ToolInvocationId), cancellationToken) is { } earlier) return earlier;
        if (await ConversationFiles.StartedCallAsync(db, tenant, request.RunId, request.ToolInvocationId, cancellationToken) is not { } call) return null;
        if (!call.Root)
            return Refused(FileRefusal.InvalidArgument, "A subagent does not return artifacts; name the file and its version in your answer, and the agent that delegated the task returns it.");
        var workspace = await ConversationFiles.LockWorkspaceAsync(db, tenant, call.ConversationId, cancellationToken);
        var versions = db.WorkspaceFiles.AsNoTracking().Where(x => x.TenantId == tenant && x.WorkspaceId == workspace && x.Path == request.Path);
        var version = workspace is null ? null : request.Version is { } wanted
            ? await versions.Where(x => x.Version == wanted).Select(x => (int?)x.Version).SingleOrDefaultAsync(cancellationToken)
            : await versions.MaxAsync(x => (int?)x.Version, cancellationToken);
        if (version is null)
            return Refused(FileRefusal.NotFound, request.Version is { } missing
                ? $"{request.Path} has no version {missing}; files_list shows the current versions."
                : $"{request.Path} does not exist; write it with files_write first.");
        if (await ReturnedAsync(db, artifacts.Where(x => x.RunId == request.RunId && x.WorkspaceId == workspace && x.Path == request.Path
                && x.Version == version), cancellationToken) is { } returned)
            return returned;
        var artifact = new AgentArtifact
        {
            ArtifactId = Guid.CreateVersion7(now), TenantId = tenant, ConversationId = call.ConversationId, RunId = request.RunId,
            ToolInvocationId = request.ToolInvocationId, WorkspaceId = workspace!.Value, Path = request.Path, Version = version.Value, Name = name,
            Format = request.Format, CreatedAt = now
        };
        db.AgentArtifacts.Add(artifact);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return await ReturnedAsync(db, artifacts.Where(x => x.ArtifactId == artifact.ArtifactId), cancellationToken);
    }

    private static async Task<ArtifactReturnOutcome?> ReturnedAsync(CorfedoDbContext db, IQueryable<AgentArtifact> artifact, CancellationToken cancellationToken) =>
        await Shown(db, artifact).SingleOrDefaultAsync(cancellationToken) is { } shown ? new() { Returned = shown.Artifact } : null;

    // The artifacts with the media type and size of the file versions they show, in the order they were returned.
    private static IQueryable<ShownArtifact> Shown(CorfedoDbContext db, IQueryable<AgentArtifact> artifacts) =>
        from artifact in artifacts
        join file in db.WorkspaceFiles.AsNoTracking() on new { artifact.TenantId, artifact.WorkspaceId, artifact.Path, artifact.Version }
            equals new { file.TenantId, file.WorkspaceId, file.Path, file.Version }
        orderby artifact.CreatedAt, artifact.ArtifactId
        select new ShownArtifact
        {
            RunId = artifact.RunId,
            Artifact = new()
            {
                ArtifactId = artifact.ArtifactId, Name = artifact.Name, Path = artifact.Path, Version = artifact.Version, MediaType = file.MediaType,
                Size = file.ByteSize
            }
        };

    private sealed record ShownArtifact
    {
        public required Guid RunId { get; init; }
        public required ArtifactReturned Artifact { get; init; }
    }

    private static ArtifactReturnOutcome Refused(string code, string message) => new() { Refused = FileRefusal.Of(code, message) };
}
