using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;

namespace Corfedo.Ai.Scripting;

/// <summary>
/// The run-bound authority of a script call: the stored run's authority with the call's invocation ID. The script's tool calls assert it to
/// Gateway.
/// </summary>
public sealed class ScriptAuthority(InvocationContext invocation)
{
    public InvocationAuthority Authority => invocation.Authority;

    public Guid TenantId => invocation.Authority.TenantId;

    /// <summary>The run of the run_script call.</summary>
    public Guid RunId => invocation.Authority.Provenance.RunId!.Value;

    /// <summary>The run_script tool call.</summary>
    public Guid? ToolInvocationId => invocation.Authority.Provenance.ToolInvocationId;
}
