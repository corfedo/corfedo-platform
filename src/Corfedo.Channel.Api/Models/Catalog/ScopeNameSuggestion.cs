using System.Text.Json.Serialization;

namespace Corfedo.Channel.Api;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RepositoryNameSuggestion), "repository")]
[JsonDerivedType(typeof(ContextNameSuggestion), "context")]
[JsonDerivedType(typeof(OwnerNameSuggestion), "owner")]
public abstract record ScopeNameSuggestion
{
    public required string Name { get; init; }
}
