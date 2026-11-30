using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Runtime.Audit.Composition;

/// <summary>The audit retention (<c>Audit</c>): applied by the Worker's retention job and shown on the workspace's privacy settings.</summary>
public sealed class AuditSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<AuditRetentionOptions>();
}
