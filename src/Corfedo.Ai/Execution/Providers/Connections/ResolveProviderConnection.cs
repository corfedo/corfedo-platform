using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Security;

namespace Corfedo.Ai.Execution.Providers.Connections;

/// <summary>A provider connection with its decrypted credential and the limits of one model, for one executor's model client.</summary>
public sealed record ProviderConnectionSecret
{
    public required AiProviderSettings Settings { get; init; }
    public required AiProviderProtocolKind Protocol { get; init; }
    public required bool Enabled { get; init; }
    public required StoredProviderCredential Credential { get; init; }
    public required AgentModelFacts Facts { get; init; }
    public override string ToString() => $"ProviderConnectionSecret {{ Kind = {Settings.Kind}, Protocol = {Protocol}, Enabled = {Enabled} }}";
}

/// <summary>A provider connection with its credential and the limits of <see cref="Model"/>. Null when the connection does not exist.</summary>
[Operation("ai.instances.provider_connection", PlatformRole.AiExecutor)]
public sealed record ResolveProviderConnection : ITenantSystemOperation<ProviderConnectionSecret?>
{
    public required Guid TenantId { get; init; }
    public required Guid ProviderConnectionId { get; init; }
    public required string Model { get; init; }
}

public sealed class ResolveProviderConnectionHandler(CorfedoDbContext db, SecretEncryption encryption)
    : IOperationHandler<ResolveProviderConnection, ProviderConnectionSecret?>
{
    public async ValueTask<ProviderConnectionSecret?> Handle(ResolveProviderConnection request, CancellationToken cancellationToken)
    {
        if (await ProviderCredentials.ReadAsync(db, encryption, request.ProviderConnectionId, cancellationToken) is not { } read) return null;
        var (connection, credential) = read;
        return new()
        {
            Settings = connection.Settings, Protocol = connection.Protocol, Enabled = connection.Enabled, Credential = credential,
            Facts = await ModelLimits.FindAsync(db, connection.ProviderConnectionId, request.Model, cancellationToken)
        };
    }
}
