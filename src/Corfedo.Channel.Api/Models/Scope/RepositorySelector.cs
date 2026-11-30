using System.Text.Json.Serialization;

namespace Corfedo.Channel.Api;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RepositoryIdSelector), "id")]
[JsonDerivedType(typeof(RepositoryNameSelector), "name")]
[JsonDerivedType(typeof(RepositoryGlobSelector), "glob")]
[JsonDerivedType(typeof(RepositoryRegexSelector), "regex")]
public abstract record RepositorySelector
{
}
