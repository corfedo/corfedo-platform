using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Integrations.Links;

/// <summary>
/// Opening and confirming a link request. Any member of the request's tenant may confirm it: the provider sign-in that follows decides which
/// external account is linked, and the link is created only for the request's external user.
/// </summary>
public sealed class LinkRequestHandlers(CorfedoDbContext db, ICurrentActor caller, LinkSession session, IEnumerable<IAccountLinkProvider> providers,
    TimeProvider time)
    : IOperationHandler<GetIntegrationLinkRequestRequest, GetIntegrationLinkRequestResponse>,
        IOperationHandler<ConfirmIntegrationLinkRequestRequest, ConfirmIntegrationLinkRequestResponse>
{
    public async ValueTask<GetIntegrationLinkRequestResponse> Handle(GetIntegrationLinkRequestRequest request, CancellationToken cancellationToken)
    {
        var found = await (from pending in db.IntegrationLinkRequests.AsNoTracking()
                           join installation in db.IntegrationInstallations on pending.InstallationId equals installation.InstallationId
                           where pending.RequestId == request.RequestId
                           select new { pending, installation.Provider, installation.ExternalWorkspaceName }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The link request does not exist.");
        return new()
        {
            RequestId = found.pending.RequestId, Provider = (IntegrationProviderKind)found.Provider, ExternalWorkspaceName = found.ExternalWorkspaceName,
            ExternalDisplayName = found.pending.ExternalDisplayName, ExpiresAt = found.pending.ExpiresAt,
            Status = Usable(found.pending, time.GetUtcNow()) ? IntegrationLinkRequestStatus.Pending : IntegrationLinkRequestStatus.Expired
        };
    }

    public async ValueTask<ConfirmIntegrationLinkRequestResponse> Handle(ConfirmIntegrationLinkRequestRequest request, CancellationToken cancellationToken)
    {
        var pending = await db.IntegrationLinkRequests.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The link request does not exist.");
        var installation = await db.IntegrationInstallations.AsNoTracking().SingleAsync(x => x.InstallationId == pending.InstallationId, cancellationToken);
        var now = time.GetUtcNow();
        if (!Usable(pending, now) || installation.State == IntegrationInstallationState.Uninstalled) return new() { Outcome = IntegrationLinkConfirmOutcome.Expired };
        if (await AccountLinks.LinkedAsync(db, installation.InstallationId, pending.ExternalUserId, caller.ActorId, cancellationToken))
            return new() { Outcome = IntegrationLinkConfirmOutcome.AlreadyLinked };
        if (AccountLinks.Provider(providers, installation.Provider) is not { } provider) return new() { Outcome = IntegrationLinkConfirmOutcome.ProviderUnavailable };

        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var attempt = new IntegrationLinkAttempt
        {
            AttemptId = Guid.NewGuid(), TenantId = caller.TenantId, RequestId = pending.RequestId, SessionId = session.SessionId, ActorId = caller.ActorId,
            CodeVerifier = verifier, CreatedAt = now, ExpiresAt = pending.ExpiresAt
        };
        db.IntegrationLinkAttempts.Add(attempt);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            // An uninstall committed since the request was read and removed it.
            return new() { Outcome = IntegrationLinkConfirmOutcome.Expired };
        }
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var address = await provider.AuthorizationUrlAsync(AccountLinks.Installation(installation), attempt.AttemptId, challenge, cancellationToken);
        return new() { Outcome = IntegrationLinkConfirmOutcome.Started, AuthorizationUrl = address.AbsoluteUri };
    }

    private static bool Usable(IntegrationLinkRequest request, DateTimeOffset now) => request.UsedAt is null && request.ExpiresAt > now;
}
