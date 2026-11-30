using Corfedo.Data.Entities.Audit;

namespace Corfedo.Runtime.Audit;

public enum AuditScope { Tenant, Installation }

/// <summary>How the audit view groups and hides actions; not stored.</summary>
public enum AuditCategory { Access, SignIn, Identity, Sources, Processing, Ai, Security, Fleet, Integrations }

/// <summary>
/// Whether an action is a settings change (an administrator changed configuration) or activity (sign-ins, sessions, discovery, indexing, serving,
/// runs and content views); not stored.
/// </summary>
public enum AuditActionKind { Change = 1, Activity }

/// <summary>A registered audited action without detail. Only the definitions in <see cref="AuditActions"/> exist.</summary>
public class AuditAction
{
    internal AuditAction(string name, AuditScope scope, AuditObjectKind subject, AuditCategory category, AuditActionKind kind, Type? detail = null)
    {
        Name = name;
        Scope = scope;
        SubjectKind = subject;
        Category = category;
        Kind = kind;
        DetailType = detail;
    }

    public string Name { get; }
    public AuditScope Scope { get; }
    public AuditObjectKind SubjectKind { get; }
    public AuditCategory Category { get; }
    public AuditActionKind Kind { get; }
    /// <summary>The detail record type; null when the action records no detail.</summary>
    public Type? DetailType { get; }

    public AuditEntry For(AuditRef subject) =>
        DetailType is null ? new() { Action = this, Subject = subject } : throw new InvalidOperationException($"{Name} requires its detail.");

    public override string ToString() => Name;
}

/// <summary>A registered audited action with its typed detail record.</summary>
public sealed class AuditAction<TDetail> : AuditAction where TDetail : class
{
    internal AuditAction(string name, AuditScope scope, AuditObjectKind subject, AuditCategory category, AuditActionKind kind)
        : base(name, scope, subject, category, kind, typeof(TDetail)) { }

    public AuditEntry For(AuditRef subject, TDetail detail) =>
        new() { Action = this, Subject = subject, Detail = detail ?? throw new ArgumentNullException(nameof(detail)) };
}

/// <summary>One audited change as its writer states it: the action, the changed object, the detail and the other objects it affects.</summary>
public sealed record AuditEntry
{
    public required AuditAction Action { get; init; }
    public required AuditRef Subject { get; init; }
    public object? Detail { get; init; }
    public IReadOnlyList<(AuditReferenceRole Role, AuditRef Object)> References { get; init; } = [];
    /// <summary>The time of the change when the writer has it from the change itself, such as the database clock; otherwise the writer's clock.</summary>
    public DateTimeOffset? At { get; init; }

    public AuditEntry With(AuditReferenceRole role, AuditRef reference) => this with { References = [.. References, (role, reference)] };
    public AuditEntry With(AuditReferenceRole role, IEnumerable<AuditRef> references) =>
        this with { References = [.. References, .. references.Select(x => (role, x))] };

    public AuditEntry WithTime(DateTimeOffset at) => this with { At = at };
}
