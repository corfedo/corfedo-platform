using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Features.Repositories.Composition;

/// <summary>
/// The repository options (<c>Repositories</c>) with the credential masking ceiling: read where workspace build inputs are computed (build
/// requests, change checks, the rebuild reconciler, progress) and by the masking setting and its read.
/// </summary>
public sealed class RepositorySettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<RepositoryOptions>();
}
