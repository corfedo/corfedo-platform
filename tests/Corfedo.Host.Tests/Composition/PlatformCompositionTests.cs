using System.Text.RegularExpressions;
using Corfedo.Host.Commands;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Host.Tests.Composition;

public sealed partial class PlatformCompositionTests
{
    [Fact]
    public async Task Every_serving_profile_builds_with_its_declared_configuration()
    {
        var result = await ServingProfiles.VerifyAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.ToString());
        Assert.Equal(17, result.Profiles.Count);
    }

    [Theory]
    [InlineData("combined")] [InlineData("gateway")] [InlineData("control")] [InlineData("worker")] [InlineData("ai-api")] [InlineData("webhooks")] [InlineData("scim")]
    [InlineData("issuer-gateway")] [InlineData("identity-and-resources")]
    [InlineData("web", "Workload:Addresses:ai-api", "Workload:Addresses:gateway")]
    [InlineData("issuer", "Workload:Addresses:gateway")]
    [InlineData("api", "Identity:OAuth:VerificationKeySetFile", "Workload:Addresses:ai-api", "Workload:Addresses:gateway")]
    [InlineData("mcp", "Identity:OAuth:VerificationKeySetFile", "Workload:Addresses:ai-api", "Workload:Addresses:gateway")]
    [InlineData("ai-executor", "Workload:Addresses:ai-scripts", "Workload:Addresses:gateway")]
    [InlineData("ai-scripts", "Workload:Addresses:gateway")]
    [InlineData("integrations", "Workload:Addresses:ai-api")]
    [InlineData("mcp-gateway", "Identity:OAuth:VerificationKeySetFile", "Workload:Addresses:ai-api")]
    public void Only_the_conditional_sections_of_absent_owners_are_missing_beside_the_unconditional_ones(string profile, params string[] missing)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = Environments.Production });
        var sources = ((IConfigurationBuilder)builder.Configuration).Sources;
        sources.Clear();
        var required = DescribeConfigurationCommand.Unconfigured(profile).Where(read => read.Requirement == "required").Select(read => read.Section).Distinct();
        builder.Configuration.AddInMemoryCollection(required.Select(section => new KeyValuePair<string, string?>(section, "configured"))
            .Append(new("Profile", profile)));
        var reported = new List<string>();
        try { builder.AddTroupe<PlatformComposition>(); }
        catch (CompositionException failure)
        {
            Assert.All(failure.Diagnostics, d => Assert.Equal("TRP005", d.Code));
            reported.AddRange(failure.Diagnostics.Select(d => MissingSection().Match(d.Message).Groups["section"].Value));
        }
        Assert.Equal(missing.Order(StringComparer.Ordinal), reported.Distinct().Order(StringComparer.Ordinal));
    }

    [GeneratedRegex(@"section (?<section>\S+) is (required because|missing)")]
    private static partial Regex MissingSection();

    [Theory]
    [InlineData("web", false)] [InlineData("issuer", true)] [InlineData("combined", true)]
    public void Only_the_issuer_completes_sign_ins(string profile, bool completes)
    {
        var builder = ServingProfiles.Builder(Path.GetTempPath(), profile);
        PlatformHost.Configure(builder, profile);
        Assert.Equal(completes, builder.Services.Any(d => d.ServiceType == typeof(Corfedo.Contracts.Identity.IWorkspaceAdmission)));
        Assert.Equal(completes, builder.Services.Any(d => d.ServiceType == typeof(Corfedo.Contracts.Identity.ISignInTestRecorder)));
    }

    // Browser sign-in and token validation both add the network policy store; the combined profile applies each store once per tick.
    [Fact]
    public void Each_snapshot_store_is_one_change_feed_subscriber()
    {
        var builder = ServingProfiles.Builder(Path.GetTempPath(), "combined");
        PlatformHost.Configure(builder, "combined");
        var stores = builder.Services.Where(d => d.ServiceType == typeof(Corfedo.Runtime.Changes.IChangeFeedSubscriber) && d.ImplementationFactory is not null)
            .Select(d => d.ImplementationFactory!.GetType().GenericTypeArguments[^1])
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Corfedo.Runtime.Snapshots.SnapshotStore<,>)).ToArray();
        Assert.Contains(typeof(Corfedo.Runtime.Snapshots.SnapshotStore<Guid, Corfedo.Identity.NetworkPolicies.TenantNetworkAccess>), stores);
        Assert.Equal(stores.Length, stores.Distinct().Count());
    }

    [Fact]
    public void Configuration_reads_only_prefixed_environment_variables_besides_the_host_settings()
    {
        var builder = ServingProfiles.Builder(Path.GetTempPath(), "worker");
        PlatformHost.Configure(builder, "worker");
        var prefixes = ((IConfigurationBuilder)builder.Configuration).Sources.OfType<EnvironmentVariablesConfigurationSource>().Select(s => s.Prefix ?? "");
        Assert.Equal(["ASPNETCORE_", "CORFEDO_", "DOTNET_"], prefixes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_missing_required_section_fails_composition_with_its_owner()
    {
        var builder = ServingProfiles.Builder(Path.GetTempPath(), "worker");
        var sources = ((IConfigurationBuilder)builder.Configuration).Sources;
        var declared = sources.OfType<MemoryConfigurationSource>().Last();
        sources.Remove(declared);
        builder.Configuration.AddInMemoryCollection(declared.InitialData!.Where(entry => !entry.Key.StartsWith("Secrets:", StringComparison.Ordinal)));
        var error = Assert.Throws<CompositionException>(() => PlatformHost.Configure(builder, "worker"));
        Assert.Contains(error.Diagnostics, d => d.Code == "TRP005" && d.Message.Contains("Secrets")
            && d.Owners.Any(o => o.Type == typeof(ProductSecrets)));
    }

    // A caller declares exactly the owners whose operations its channels may invoke, through those owners' host components.
    [Fact]
    public void The_calls_rule_rejects_missing_and_unreached_destinations_and_a_destination_must_host_an_owner()
    {
        Assert.Empty(CallDiagnostics<Corfedo.Host.Transport.WebCalls>());
        var missing = Assert.Single(CallDiagnostics<WebCallsWithoutAiApi>());
        Assert.Equal(("CFDCALL001", "web may invoke ai-api operations but declares no destination for it."), (missing.Code, missing.Message));
        Assert.Contains(missing.Owners, owner => owner.Type == typeof(WebCallsWithoutAiApi));
        var unreached = Assert.Single(CallDiagnostics<IssuerCallsAiApi>());
        Assert.Equal(("CFDCALL002", "issuer declares ai-api, which exposes no operation to it."), (unreached.Code, unreached.Message));
        var error = Assert.Throws<InvalidOperationException>(() => CallDiagnostics<McpCallsPublicListener>());
        Assert.Equal("mcp declares PublicListener as a destination, which hosts no operation owner.", error.Message);
    }

    private static CompositionDiagnostic[] CallDiagnostics<TCalls>() where TCalls : IComponent, new()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new());
        var manifest = Corfedo.Testing.Composition.ComponentHost.Compose<TCalls>(builder, new Dictionary<string, string?>
        {
            ["Workload:Addresses:gateway"] = "https://gateway.invalid:8443", ["Workload:Addresses:ai-api"] = "https://ai-api.invalid:8443",
            ["Workload:TrustDomain"] = Corfedo.Testing.Transport.TestCertificates.TrustDomain, ["Workload:CertificateAuthorities"] = "ca.crt", ["Workload:Certificate"] = "workload.crt",
            ["Workload:Key"] = "workload.key"
        });
        return [.. new Corfedo.Host.Transport.CallsRule().Evaluate(manifest)];
    }

    private sealed class WebCallsWithoutAiApi : IComponent
    {
        public void Compose(IComponentBuilder component) =>
            Corfedo.Host.Transport.Calls.Declare(component, Corfedo.Contracts.Execution.PlatformRole.Web, d => d.To<Corfedo.Host.Roles.GatewayHost>());
    }

    private sealed class IssuerCallsAiApi : IComponent
    {
        public void Compose(IComponentBuilder component) => Corfedo.Host.Transport.Calls.Declare(component, Corfedo.Contracts.Execution.PlatformRole.Issuer,
            d => d.To<Corfedo.Host.Roles.GatewayHost>().To<Corfedo.Host.Roles.AiApiHost>());
    }

    private sealed class McpCallsPublicListener : IComponent
    {
        public void Compose(IComponentBuilder component) => Corfedo.Host.Transport.Calls.Declare(component, Corfedo.Contracts.Execution.PlatformRole.Mcp,
            d => d.To<Corfedo.Host.Roles.GatewayHost>().To<Corfedo.Host.Transport.PublicListener>());
    }
}
