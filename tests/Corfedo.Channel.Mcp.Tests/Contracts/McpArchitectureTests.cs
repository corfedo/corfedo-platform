using Corfedo.Contracts.Execution;
namespace Corfedo.Channel.Mcp.Tests.Contracts;

[Trait("Category", "Unit")]
public sealed class McpArchitectureTests
{
    [Fact]
    public void Mcp_references_only_application_contracts_and_the_tool_catalog_in_the_product_graph()
    {
        var references = typeof(McpEndpoints).Assembly.GetReferencedAssemblies()
            .Where(reference => reference.Name!.StartsWith("Corfedo.", StringComparison.Ordinal))
            .Select(reference => reference.Name!).Order().ToArray();
        Assert.Equal(["Corfedo.Contracts", "Corfedo.Tools", "Corfedo.Troupe", "Corfedo.Troupe.AspNetCore"], references);
        // MCP is exposed to exactly the operations of the catalog's tools and of Corfedo AI's tools and resources.
        Assert.Equal(new[]
        {
            typeof(Corfedo.Contracts.Ai.StartAgentRunRequest), typeof(Corfedo.Contracts.Ai.WatchAgentRunRequest), typeof(Corfedo.Contracts.Ai.CancelAgentRunRequest), typeof(Corfedo.Contracts.Ai.GetConversationRequest),
            typeof(Corfedo.Contracts.Ai.ReadAiConversationFileRequest), typeof(Corfedo.Contracts.Ai.GetAiClientAgentStatusRequest),
            typeof(Corfedo.Contracts.Repositories.ListRepositoryChoicesRequest), typeof(Corfedo.Contracts.Repositories.ResolveRepositoriesRequest),
            typeof(Corfedo.Contracts.Search.SearchCodeRequest), typeof(Corfedo.Contracts.Search.FindCodeUsagesRequest), typeof(Corfedo.Contracts.Search.ReadCodeFileRequest), typeof(Corfedo.Contracts.Search.ListCodeTreeRequest),
            typeof(Corfedo.Contracts.Dependencies.ListRepositoryDependenciesRequest), typeof(Corfedo.Contracts.Dependencies.CompletePackagesRequest),
            typeof(Corfedo.Contracts.Dependencies.GetPackageUsageRequest), typeof(Corfedo.Contracts.Dependencies.ListPackageRepositoriesRequest),
            typeof(Corfedo.Contracts.Dependencies.ListPackageDirectoryRequest),
            typeof(Corfedo.Contracts.Vulnerabilities.ListSecurityFindingsRequest), typeof(Corfedo.Contracts.Vulnerabilities.ListRepositorySecurityFindingsRequest),
            typeof(Corfedo.Contracts.Vulnerabilities.GetSecurityFindingRequest), typeof(Corfedo.Contracts.Vulnerabilities.ListSecurityAdvisoriesRequest),
            typeof(Corfedo.Contracts.Vulnerabilities.GetSecurityAdvisoryRequest)
        }.Select(x => x.Name).Order(),
            Exposed.Select(x => x.Name).Order());
        Assert.DoesNotContain(typeof(Corfedo.Contracts.Identity.GetPersonalApiKeyPolicyRequest), Exposed);
        foreach (var operation in new[] { typeof(Corfedo.Contracts.Identity.GetApiKeyPolicyRequest), typeof(Corfedo.Contracts.Identity.SetTenantApiKeyPolicyRequest), typeof(Corfedo.Contracts.Identity.SetMemberApiKeyPolicyRequest), typeof(Corfedo.Contracts.Identity.CreatePersonalApiKeyRequest), typeof(Corfedo.Contracts.Identity.CreateServiceAccountApiKeyRequest), typeof(Corfedo.Contracts.Identity.ReplaceApiKeyPublicKeysRequest), typeof(Corfedo.Contracts.Identity.ListApiKeyRepositoryChoicesRequest), typeof(Corfedo.Contracts.Identity.CheckApiKeyRepositoriesRequest), typeof(Corfedo.Contracts.Identity.ListServiceAccountsRequest), typeof(Corfedo.Contracts.Identity.CreateServiceAccountRequest), typeof(Corfedo.Contracts.Identity.ChangeServiceAccountRequest) })
            Assert.DoesNotContain(operation, Exposed);
        Assert.Empty(typeof(McpEndpoints).Assembly.GetCustomAttributes(typeof(System.Runtime.CompilerServices.InternalsVisibleToAttribute), false));
    }

    private static readonly Type[] Exposed = Corfedo.Generated.Operations.Create().Operations
        .Where(x => x.Exposure.Contains(Corfedo.Contracts.Execution.PlatformRole.Mcp)).Select(x => x.Request).ToArray();
}
