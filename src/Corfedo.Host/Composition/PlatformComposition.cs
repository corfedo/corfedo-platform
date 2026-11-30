using Corfedo.Contracts.Hosting;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;

namespace Corfedo.Host.Composition;

/// <summary>
/// The platform's roles and the serving profiles it supports; <c>serve --profile NAME</c> selects one. The middleware stages run in this order: routing,
/// operation admission on the internal listener, the error handling of the public API and MCP,
/// workspace host resolution, OAuth path scoping, the Web API, authentication, channel admission, authorization and the web client's assets.
/// </summary>
public sealed class PlatformComposition : ICompositionDefinition
{
    public void Define(ICompositionDefinitionBuilder definition)
    {
        definition
            // Every role in one process.
            .Profile("combined", p => p
                .Role<WebRole>()
                .Role<IssuerRole>()
                .Role<ApiRole>()
                .Role<McpRole>()
                .Role<GatewayRole>()
                .Role<ControlRole>()
                .Role<WorkerRole>()
                .Role<AiApiRole>()
                .Role<AiExecutorRole>()
                .Role<AiScriptsRole>()
                .Role<WebhooksRole>()
                .Role<IntegrationsRole>()
                .Role<ScimRole>())
            // One role per process.
            .Profile("web", p => p.Role<WebRole>())
            .Profile("issuer", p => p.Role<IssuerRole>())
            .Profile("api", p => p.Role<ApiRole>())
            .Profile("mcp", p => p.Role<McpRole>())
            .Profile("gateway", p => p.Role<GatewayRole>())
            .Profile("control", p => p.Role<ControlRole>())
            .Profile("worker", p => p.Role<WorkerRole>())
            .Profile("ai-api", p => p.Role<AiApiRole>())
            .Profile("ai-executor", p => p.Role<AiExecutorRole>())
            .Profile("ai-scripts", p => p.Role<AiScriptsRole>())
            .Profile("webhooks", p => p.Role<WebhooksRole>())
            .Profile("integrations", p => p.Role<IntegrationsRole>())
            .Profile("scim", p => p.Role<ScimRole>())
            // Public roles served together with the gateway they call.
            .Profile("issuer-gateway", p => p.Role<IssuerRole>().Role<GatewayRole>())
            .Profile("mcp-gateway", p => p.Role<McpRole>().Role<GatewayRole>())
            .Profile("identity-and-resources", p => p
                .Role<IssuerRole>()
                .Role<GatewayRole>()
                .Role<ApiRole>()
                .Role<McpRole>()
                .Role<AiApiRole>())
            .Rule(new CallsRule());

        definition.Stages(Stages.Order);
    }
}
