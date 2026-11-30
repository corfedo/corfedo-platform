using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Integrations.Apps;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>Records that a signed URL verification proved a tenant app's signing secret; invoked for the app's tenant.</summary>
[Operation("integrations.slack_apps.signing_secret_checked", PlatformRole.Webhooks)]
public sealed record RecordSigningSecretCheck : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid AppId { get; init; }
    public required Guid SecretId { get; init; }
}

public sealed class RecordSigningSecretCheckHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<RecordSigningSecretCheck, Unit>
{
    public async ValueTask<Unit> Handle(RecordSigningSecretCheck request, CancellationToken cancellationToken)
    {
        await IntegrationAppChecks.RecordAsync(db, request.AppId, request.SecretId, null, time.GetUtcNow(), cancellationToken);
        return default;
    }
}
