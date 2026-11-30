using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Scope;
using Corfedo.Intelligence.Dependencies.Packages;
using Corfedo.Intelligence.Vulnerabilities.Reads;

namespace Corfedo.Intelligence;

/// <summary>Resolves the depends_on: and affected_by: qualifiers of a read against the builds search reads.</summary>
public sealed class ProjectionQualifierResolver(DependencyQualifierResolver dependencies, AdvisoryQualifierResolver advisories) : IProjectionQualifierResolver
{
    public async Task<IReadOnlyDictionary<CodeScopeQualifier, ProjectionQualifierMatch>> ResolveAsync(IReadOnlyList<CodeScopeQualifier> qualifiers,
        IReadOnlyList<long> candidates, Func<long, Guid?> routed, CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>(
            await dependencies.ResolveAsync(qualifiers, candidates, routed, cancellationToken));
        foreach (var (qualifier, match) in await advisories.ResolveAsync(qualifiers, candidates, routed, cancellationToken)) resolved[qualifier] = match;
        return resolved;
    }
}
