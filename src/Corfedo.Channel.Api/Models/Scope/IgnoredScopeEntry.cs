using System.Text.Json.Serialization;

namespace Corfedo.Channel.Api;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(IgnoredRepositorySelection), "repository")]
[JsonDerivedType(typeof(IgnoredContextSelection), "context")]
[JsonDerivedType(typeof(IgnoredOrganizationSelection), "organization")]
public abstract record IgnoredScopeEntry
{
}
