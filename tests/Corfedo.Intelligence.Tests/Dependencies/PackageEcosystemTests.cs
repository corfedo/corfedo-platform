using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Vulnerabilities;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies;

[Trait("Category", "Unit")]
public sealed class PackageEcosystemTests
{
    // Findings join evidence on (ecosystem, canonical name), so an evidence name must equal the name advisories give it.
    [Fact]
    public void Matched_ecosystems_name_packages_like_their_advisory_ecosystem_and_order_versions_by_the_package_order()
    {
        string[] names = ["JSONStream", "Serde_JSON", "Django_Rest..Framework", "Newtonsoft.Json", "org.Apache:Lib", "Github/CodeQL-Action/init"];
        foreach (var (ecosystem, rules) in VulnerabilityEcosystems.Supported)
        {
            foreach (var name in names)
                Assert.Equal(PackageEcosystems.CanonicalName(rules.Advisory, name), PackageEcosystems.CanonicalName(ecosystem, name));
            Assert.Same(PackageEcosystems.Of(ecosystem).Order, rules.Ordering.Ecosystem);
        }
    }

    [Fact]
    public void Every_ecosystem_has_package_facts()
    {
        foreach (var ecosystem in Enum.GetValues<E>())
        {
            var facts = PackageEcosystems.Of(ecosystem);
            Assert.Equal(VulnerabilityEcosystems.Of(ecosystem) is not null || ecosystem is E.Terraform or E.Swift, facts.Order is not null);
        }
        // Workflow refs and queries name an action release with or without its leading 'v'.
        var actions = PackageEcosystems.Of(E.GithubActions).TextOrder!;
        Assert.True(actions.TryCompare("v4.1.1", "4.1.1", out var sign) && sign == 0);
        Assert.Null(PackageEcosystems.Of(E.GithubActions).Order!.Parse("v4"));
        Assert.Equal(E.Maven, PackageEcosystems.Of(E.Gradle).Names);
    }

    // A Terraform provider source without a host names the public registry, case-insensitively, as the lock writes it. Addresses with a
    // host, registry modules (three or four parts) and other module sources keep their spelling.
    [Fact]
    public void Terraform_provider_names_without_a_host_take_the_public_registry()
    {
        Assert.Equal("registry.terraform.io/hashicorp/aws", PackageEcosystems.CanonicalName(E.Terraform, "hashicorp/aws"));
        Assert.Equal("registry.terraform.io/hashicorp/aws", PackageEcosystems.CanonicalName(E.Terraform, "HashiCorp/AWS"));
        foreach (var name in new[] { "registry.terraform.io/hashicorp/aws", "registry.opentofu.org/hashicorp/null", "terraform-aws-modules/vpc/aws",
                     "app.terraform.io/Acme/network/aws", "github.com/Acme/modules", "child_a", "Azure/caf-enterprise-scale/azurerm" })
            Assert.Equal(name, PackageEcosystems.CanonicalName(E.Terraform, name));
    }
}
