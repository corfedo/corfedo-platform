using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Execution;

/// <summary>
/// Derives the authority of a run-bound invocation from its stored run. The asserted authority supplies only the tenant, run and tool
/// invocation to look up; actor, permissions, selection, continuity and provenance come from the run. Resolved in a system scope bound to
/// the asserted tenant.
/// </summary>
public interface IRunBoundAuthority
{
    /// <summary>The run's authority, or null when the run does not exist in the tenant, is terminal, cancellation-requested or past its
    /// deadline, or the tool invocation is not a started call of that run.</summary>
    ValueTask<InvocationAuthority?> ResolveAsync(InvocationAuthority asserted, CancellationToken cancellationToken);
}
