using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Data.Entities.Ai;

public enum ConversationState { Active = 0, Deleted = 1 }

/// <summary>
/// Where a conversation started and continues: Web, a Slack thread, the public API or MCP. Web shows Slack and API conversations read-only;
/// MCP conversations are visible only to MCP.
/// </summary>
public enum ConversationSource { Web = 0, Slack = 1, Api = 2, Mcp = 3, Teams = 4 }

/// <summary>A conversation thread, private to its owner.</summary>
public sealed class Conversation
{
    public Guid ConversationId { get; set; }
    public Guid TenantId { get; set; }
    public Guid OwnerActorId { get; set; }
    public ConversationSource Source { get; set; }
    public string Title { get; set; } = "";
    public ConversationState State { get; set; }
    public int MessageCount { get; set; }
    // The last evidence ordinal assigned in the conversation; citation keys are allocated from it.
    public int LastEvidenceOrdinal { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastActivityAt { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>
/// A user message. Its client message ID is the idempotency key of the run it starts; it records the effective profile version, context
/// references and source restriction it was sent with, and the fingerprint of the request that sent it, which a repeat must match.
/// </summary>
public sealed class ConversationMessage
{
    public Guid MessageId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid AuthorActorId { get; set; }
    public Guid ClientMessageId { get; set; }
    public int Ordinal { get; set; }
    public string Text { get; set; } = "";
    public Guid ProfileId { get; set; }
    public int ProfileVersion { get; set; }
    public MessageSourceRestriction SourceRestriction { get; set; } = new();
    public List<MessageContextReference> ContextReferences { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public byte[] RequestFingerprint { get; set; } = [];
}

public enum MessageSourceMode { All = 0, Only = 1 }

/// <summary>The sources a message allowed its run to read, as selected: repositories and saved contexts.</summary>
public sealed class MessageSourceRestriction
{
    public MessageSourceMode Mode { get; set; }
    public long[] RepositoryIds { get; set; } = [];
    public Guid[] SavedContextIds { get; set; } = [];
}

public enum ContextReferenceKind
{
    Repository = 0, Source = 1, Symbol = 2, Directory = 3, Quote = 5, DiagramNode = 6, Search = 7, Finding = 8, Advisory = 9, Package = 10
}

/// <summary>
/// A typed reference a message is about, with the display label captured when it was picked: evidence in a repository, text quoted from
/// the conversation, a diagram node, a search, a finding, an advisory or a package. Fields outside the kind's identity are null.
/// </summary>
public sealed class MessageContextReference
{
    public ContextReferenceKind Kind { get; set; }
    public long? RepositoryId { get; set; }
    public string? Revision { get; set; }
    public string? Path { get; set; }
    public int? StartLine { get; set; }
    public int? EndLine { get; set; }
    public int? SymbolOrdinal { get; set; }
    public string Label { get; set; } = "";
    public string? Text { get; set; }
    public Guid? MessageId { get; set; }
    public Guid? RunId { get; set; }
    public string? Title { get; set; }
    public bool? CaseSensitive { get; set; }
    public long? FindingId { get; set; }
    public string? AdvisoryId { get; set; }
    public DependencyEcosystem? Ecosystem { get; set; }
    public string? PackageName { get; set; }
    public string? Version { get; set; }
}

/// <summary>The working area of a conversation: files its runs produced or materialized. Created with the conversation's first file.</summary>
public sealed class Workspace
{
    public Guid WorkspaceId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// One version of a workspace file; versions never change, and a path's current version is its highest. A version an agent wrote records its
/// run, the tool invocation that wrote it and the write's position within that invocation, so the invocation run again gets it back.
/// </summary>
public sealed class WorkspaceFile
{
    public const int MaximumPathLength = 1024, MaximumMediaTypeLength = 200;

    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Path { get; set; } = "";
    public int Version { get; set; }
    public string MediaType { get; set; } = "";
    public long ByteSize { get; set; }
    public int LineCount { get; set; }
    public byte[] ContentHash { get; set; } = [];
    public byte[] Content { get; set; } = [];
    public Guid? RunId { get; set; }
    public Guid? ToolInvocationId { get; set; }
    public int? WritePosition { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A citation of an evidence item in a file version, resolved from its <c>cite:</c> links when the version was written; <see cref="Number"/>
/// orders the version's distinct citation targets. The optional lines point to a place in the cited file.
/// </summary>
public sealed class FileCitation
{
    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Path { get; set; } = "";
    public int Version { get; set; }
    public int Number { get; set; }
    public int Ordinal { get; set; }
    public int? StartLine { get; set; }
    public int? EndLine { get; set; }
}

/// <summary>
/// An output for people that a run returned: a file version of its conversation, shown in the run's message. Artifacts have no versions; a
/// file returned again in a later run is a new artifact. The tool invocation that returned it gets it back when it runs again.
/// </summary>
public sealed class AgentArtifact
{
    public const int MaximumNameLength = 200;

    public Guid ArtifactId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid RunId { get; set; }
    public Guid ToolInvocationId { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Path { get; set; } = "";
    public int Version { get; set; }
    public string Name { get; set; } = "";
    public ArtifactFormat Format { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>How an artifact is exported: <see cref="Original"/> is the file version as written.</summary>
public enum ArtifactFormat { Original = 0 }
