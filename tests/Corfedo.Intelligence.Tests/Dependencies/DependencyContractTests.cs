using Corfedo.Contracts.Dependencies;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Tests.Dependencies;

[Trait("Category", "Unit")]
public sealed class DependencyContractTests
{
    [Fact]
    public void Ecosystem_values_preserve_the_stored_contract()
    {
        string[] names = ["Npm", "Cargo", "Pypi", "Maven", "Nuget", "Go", "Rubygems", "Packagist", "Pub", "Hex", "Hackage", "Swift",
            "Vcpkg", "Conan", "Docker", "Gradle", "Terraform", "GithubActions", "Pulumi"];
        Assert.Equal(names.Select((name, value) => (name, value)), Enum.GetValues<DependencyEcosystem>().Select(x => (x.ToString(), (int)x)));
    }

    // Reads convert stored values to contract values by number, so both enums need the same names at the same values.
    [Theory]
    [InlineData(typeof(DependencyEcosystem), typeof(Evidence.DependencyEcosystem))]
    [InlineData(typeof(DependencyFileKind), typeof(Evidence.DependencyFileKind))]
    [InlineData(typeof(DependencyFileOutcome), typeof(Evidence.DependencyFileOutcome))]
    [InlineData(typeof(DependencyKind), typeof(Evidence.DependencyKind))]
    [InlineData(typeof(DependencyResolution), typeof(Evidence.DependencyResolution))]
    [InlineData(typeof(DependencySourceKind), typeof(Evidence.DependencySourceKind))]
    [InlineData(typeof(DependencyReferenceKind), typeof(Evidence.DependencyReferenceKind))]
    [InlineData(typeof(DependencyHashKind), typeof(Evidence.DependencyHashKind))]
    [InlineData(typeof(DependencyHashAlgorithm), typeof(Evidence.DependencyHashAlgorithm))]
    public void Contract_enums_match_the_stored_enums_by_name_and_value(Type contract, Type stored)
    {
        static (string, long)[] Members(Type type) =>
            [.. Enum.GetValues(type).Cast<object>().Select(x => (Enum.GetName(type, x)!, Convert.ToInt64(x, System.Globalization.CultureInfo.InvariantCulture)))];
        Assert.Equal(Members(stored), Members(contract));
    }
}
