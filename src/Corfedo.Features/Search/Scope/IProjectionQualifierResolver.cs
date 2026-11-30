using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Search.Scope;

/// <summary>Resolves the qualifiers of a read that match against dependency and advisory projections. Intelligence owns the projections and
/// provides the implementation.</summary>
public interface IProjectionQualifierResolver
{
    /// <param name="candidates">The repositories the caller may search.</param>
    /// <param name="routed">The build search reads for a repository; null when it has none.</param>
    Task<IReadOnlyDictionary<CodeScopeQualifier, ProjectionQualifierMatch>> ResolveAsync(IReadOnlyList<CodeScopeQualifier> qualifiers,
        IReadOnlyList<long> candidates, Func<long, Guid?> routed, CancellationToken cancellationToken);
}
