using System.Text.Json;
using Corfedo.Contracts.Dependencies;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Unit")]
public sealed class BrowserDependencyMappingTests
{
    [Fact]
    public void Ecosystems_map_by_name_and_number_and_serialize_as_browser_strings()
    {
        Assert.Equal(Enum.GetNames<DependencyEcosystem>(), Enum.GetNames<BrowserDependencyEcosystem>());
        Assert.Equal(Enum.GetValues<DependencyEcosystem>().Select(x => (int)x), Enum.GetValues<BrowserDependencyEcosystem>().Select(x => (int)x));
        Assert.Equal(17, (int)BrowserDependencyEcosystem.GithubActions);
        Assert.Equal(18, (int)BrowserDependencyEcosystem.Pulumi);
        foreach (var ecosystem in Enum.GetValues<BrowserDependencyEcosystem>())
        {
            Assert.Equal(ecosystem.ToString(), BrowserDependencyMapping.Ecosystem(ecosystem).ToString());
            var suggestion = BrowserDependencyMapping.Suggestion(new PackageSuggestion
            {
                Ecosystem = (DependencyEcosystem)ecosystem, CanonicalName = "networking", DisplayName = "networking", Insertion = PackageNames.Token((DependencyEcosystem)ecosystem) + "/networking"
            });
            Assert.Equal(ecosystem, suggestion.Ecosystem);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(suggestion, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            Assert.Equal(ecosystem.ToString(), json.RootElement.GetProperty("ecosystem").GetString());
        }
    }
}
