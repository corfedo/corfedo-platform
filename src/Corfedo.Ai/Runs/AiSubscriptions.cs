using Corfedo.Contracts.Integrations;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Ai.Runs;

/// <summary>The AI API's subscription to integration events: an installation is the credential of runs started through it.</summary>
public static class AiSubscriptions
{
    public const string Area = "ai";

    [Subscription(Area)] public static readonly JobDefinition<IntegrationInstallationRevoked> InstallationRevoked = EventSubscriptions.Define<IntegrationInstallationRevoked>(Area);
}

public sealed class AiEventHandler(OperationInvoker destination) : IEventHandler<IntegrationInstallationRevoked>
{
    public async ValueTask HandleAsync(IntegrationInstallationRevoked message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new RevokeCredential
        {
            TenantId = message.TenantId, CredentialReference = message.InstallationId, Revision = message.Revision
        }, cancellationToken);
}
