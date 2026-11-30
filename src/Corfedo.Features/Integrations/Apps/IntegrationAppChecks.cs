using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Apps;

/// <summary>
/// Records a check of a tenant app's credential (<see cref="IntegrationAppCheck"/>). The row changes only when the outcome does: the first
/// success after a failure, a failure after a success or with another code, or a check of another credential, which starts the row over.
/// Repeated outcomes write nothing, so reconnecting connections and retried verifications add no writes.
/// </summary>
public static class IntegrationAppChecks
{
    public static Task RecordAsync(CorfedoDbContext db, Guid appId, Guid credentialId, string? failureCode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        DateTimeOffset? succeeded = failureCode is null ? now : null, failed = failureCode is null ? null : now;
        var code = failureCode is null ? null : failureCode.Length <= IntegrationAppCheck.MaximumFailureCodeLength ? failureCode
            : failureCode[..IntegrationAppCheck.MaximumFailureCodeLength];
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO channels.integration_app_checks AS c ("AppId", "CredentialId", "SucceededAt", "FailedAt", "FailureCode")
            VALUES ({appId}, {credentialId}, {succeeded}, {failed}, {code})
            ON CONFLICT ("AppId") DO UPDATE SET
                "CredentialId" = EXCLUDED."CredentialId",
                "SucceededAt" = COALESCE(EXCLUDED."SucceededAt", CASE WHEN c."CredentialId" = EXCLUDED."CredentialId" THEN c."SucceededAt" END),
                "FailedAt" = COALESCE(EXCLUDED."FailedAt", CASE WHEN c."CredentialId" = EXCLUDED."CredentialId" THEN c."FailedAt" END),
                "FailureCode" = CASE WHEN EXCLUDED."FailedAt" IS NOT NULL THEN EXCLUDED."FailureCode"
                    WHEN c."CredentialId" = EXCLUDED."CredentialId" THEN c."FailureCode" END
            WHERE c."CredentialId" <> EXCLUDED."CredentialId"
                OR EXCLUDED."FailedAt" IS NULL AND (c."SucceededAt" IS NULL OR c."FailedAt" > c."SucceededAt")
                OR EXCLUDED."FailedAt" IS NOT NULL AND (c."FailedAt" IS NULL OR c."SucceededAt" > c."FailedAt" OR c."FailureCode" <> EXCLUDED."FailureCode")
            """, cancellationToken);
    }
}
