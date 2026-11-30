using Corfedo.Runtime.Execution;

namespace Corfedo.Features.Integrations.Links;

/// <summary>
/// The browser session of the invocation, which link attempts and pending installs are bound to. Their operations are exposed to Web only.
/// </summary>
public sealed class LinkSession(InvocationContext invocation)
{
    public Guid SessionId => invocation.Authority.ContinuityId;
}
