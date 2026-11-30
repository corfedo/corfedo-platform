using System.Net;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Providers;

[Trait("Category", "Unit")]
public sealed class ProviderEgressTests
{
    [Theory]
    [InlineData(ProviderEgressMode.Strict, "https://api.example.com/v1", true)]
    [InlineData(ProviderEgressMode.Strict, "http://api.example.com/v1", false)]
    [InlineData(ProviderEgressMode.Strict, "https://203.0.114.1/v1", false)]
    [InlineData(ProviderEgressMode.Strict, "https://[2606:4700::1]/v1", false)]
    [InlineData(ProviderEgressMode.AllowPrivateNetwork, "https://10.0.0.5/v1", true)]
    [InlineData(ProviderEgressMode.AllowPrivateNetwork, "http://llm.internal/v1", false)]
    [InlineData(ProviderEgressMode.Insecure, "http://127.0.0.1:8400/v1", true)]
    [InlineData(ProviderEgressMode.Insecure, "ftp://127.0.0.1/v1", false)]
    public void Modes_allow_schemes_and_hosts(ProviderEgressMode mode, string url, bool allowed) =>
        Assert.Equal(allowed, new ProviderEgress { Mode = mode }.Rejection(new Uri(url)) is null);

    [Fact]
    public void Resolved_addresses_are_checked_only_under_strict_egress()
    {
        var loopback = IPAddress.Loopback;
        Assert.False(new ProviderEgress().Allows(loopback));
        Assert.True(new ProviderEgress { Mode = ProviderEgressMode.AllowPrivateNetwork }.Allows(loopback));
        Assert.True(new ProviderEgress { Mode = ProviderEgressMode.Insecure }.Allows(loopback));
    }

    [Fact]
    public void Endpoint_overrides_name_fixed_endpoint_kinds_and_obey_the_mode()
    {
        var mock = new Dictionary<AiProviderKind, string> { [AiProviderKind.Anthropic] = "http://localhost:8400" };
        Assert.Throws<InvalidOperationException>(() => new ProviderEgress { Endpoints = mock }.Validate());
        new ProviderEgress { Mode = ProviderEgressMode.Insecure, Endpoints = mock }.Validate();
        Assert.Throws<InvalidOperationException>(() => new ProviderEgress
        {
            Mode = ProviderEgressMode.Insecure, Endpoints = new() { [AiProviderKind.OpenAiCompatible] = "http://localhost:8400/v1" }
        }.Validate());
        Assert.Equal("http://localhost:8400", new ProviderEgress { Mode = ProviderEgressMode.Insecure, Endpoints = mock }.Endpoint(AiProviderKind.Anthropic));
    }

    [Fact]
    public void Identity_endpoint_overrides_obey_the_mode()
    {
        var mock = new Dictionary<ProviderIdentityService, string> { [ProviderIdentityService.Entra] = "http://localhost:8400" };
        Assert.Throws<InvalidOperationException>(() => new ProviderEgress { IdentityEndpoints = mock }.Validate());
        new ProviderEgress { Mode = ProviderEgressMode.Insecure, IdentityEndpoints = mock }.Validate();
        Assert.Throws<InvalidOperationException>(() => new ProviderEgress
        {
            Mode = ProviderEgressMode.Insecure, IdentityEndpoints = new() { [ProviderIdentityService.Entra] = "http://localhost:8400?tenant=x" }
        }.Validate());
        Assert.Equal("http://localhost:8400", new ProviderEgress { Mode = ProviderEgressMode.Insecure, IdentityEndpoints = mock }
            .IdentityEndpoint(ProviderIdentityService.Entra));
    }

    // Endpoints derived from settings follow them, with the protocol's path; an override replaces both the model-call and the model-list endpoint.
    [Fact]
    public void Bedrock_endpoints_follow_the_Region_and_the_protocol_unless_overridden()
    {
        var settings = new BedrockProviderSettings { Region = "eu-west-3" };
        var strict = new ProviderEgress();
        Assert.Equal("https://bedrock-runtime.eu-west-3.amazonaws.com/anthropic",
            ProviderEndpoints.ModelCalls(settings, AiProviderProtocolKind.AnthropicMessages, strict));
        Assert.Equal("https://bedrock-runtime.eu-west-3.amazonaws.com/openai/v1", ProviderEndpoints.ModelCalls(settings, AiProviderProtocolKind.ChatCompletions, strict));
        Assert.Equal("https://bedrock.eu-west-3.amazonaws.com", ProviderEndpoints.ModelList(settings, strict));

        var mock = new ProviderEgress { Mode = ProviderEgressMode.Insecure, Endpoints = new() { [AiProviderKind.Bedrock] = "http://localhost:8400" } };
        mock.Validate();
        Assert.Equal("http://localhost:8400/openai/v1", ProviderEndpoints.ModelCalls(settings, AiProviderProtocolKind.OpenAiResponses, mock));
        Assert.Equal("http://localhost:8400", ProviderEndpoints.ModelList(settings, mock));
        Assert.Equal("https://api.openai.com/v1", ProviderEndpoints.ModelList(new OpenAiProviderSettings(), strict));
    }

    // Foundry's Claude route is on the resource's Foundry host and its OpenAI routes and credential check on its Azure OpenAI host; an override
    // replaces both hosts.
    [Fact]
    public void Foundry_endpoints_follow_the_resource_and_the_protocol_unless_overridden()
    {
        var settings = new FoundryProviderSettings { Resource = "contoso-ai" };
        var strict = new ProviderEgress();
        Assert.Equal("https://contoso-ai.services.ai.azure.com/anthropic", ProviderEndpoints.ModelCalls(settings, AiProviderProtocolKind.AnthropicMessages, strict));
        Assert.Equal("https://contoso-ai.openai.azure.com/openai/v1", ProviderEndpoints.ModelCalls(settings, AiProviderProtocolKind.OpenAiResponses, strict));
        Assert.Equal("https://contoso-ai.openai.azure.com", ProviderEndpoints.ModelList(settings, strict));

        var mock = new ProviderEgress { Mode = ProviderEgressMode.Insecure, Endpoints = new() { [AiProviderKind.Foundry] = "http://localhost:8400" } };
        mock.Validate();
        Assert.Equal("http://localhost:8400/anthropic", ProviderEndpoints.ModelCalls(settings, AiProviderProtocolKind.AnthropicMessages, mock));
        Assert.Equal("http://localhost:8400/openai/v1", ProviderEndpoints.ModelCalls(settings, AiProviderProtocolKind.ChatCompletions, mock));
        Assert.Equal("http://localhost:8400", ProviderEndpoints.ModelList(settings, mock));
    }

    // Vertex AI calls go to the location's host, or the global host, under the project and location; an override replaces only the host.
    [Fact]
    public void Vertex_endpoints_follow_the_location_and_keep_the_project_path_under_an_override()
    {
        var regional = new VertexProviderSettings { ProjectId = "my-project", Location = "europe-west4" };
        var strict = new ProviderEgress();
        Assert.Equal("https://europe-west4-aiplatform.googleapis.com/v1/projects/my-project/locations/europe-west4/publishers/google",
            ProviderEndpoints.ModelCalls(regional, AiProviderProtocolKind.Gemini, strict));
        Assert.Equal("https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/publishers/anthropic",
            ProviderEndpoints.ModelCalls(regional with { Location = "global" }, AiProviderProtocolKind.AnthropicMessages, strict));
        Assert.Equal("https://europe-west4-aiplatform.googleapis.com/v1/projects/my-project/locations/europe-west4", ProviderEndpoints.ModelList(regional, strict));

        var mock = new ProviderEgress { Mode = ProviderEgressMode.Insecure, Endpoints = new() { [AiProviderKind.Vertex] = "http://mock.test:8400/" } };
        mock.Validate();
        Assert.Equal("http://mock.test:8400/v1/projects/my-project/locations/europe-west4/publishers/anthropic",
            ProviderEndpoints.ModelCalls(regional, AiProviderProtocolKind.AnthropicMessages, mock));
        Assert.Equal("http://mock.test:8400/v1/projects/my-project/locations/europe-west4", ProviderEndpoints.ModelList(regional, mock));
    }
}
