using Corfedo.Data.Entities.Audit;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>
/// The supported-hook integration with the OAuth framework: parent-row locking for codes and refresh tokens, checked
/// redemption, atomic client-assertion replay consumption and commit-before-response for every protocol response.
/// </summary>
internal sealed class OAuthPipeline(OAuthRequestTransaction transaction, IOpenIddictTokenManager tokens,
    OAuthSettings options, TimeProvider time, ClientConnectionRevocation revocation, AuditLog audit, IOAuthPipelineObserver? observer = null) :
    IOpenIddictServerHandler<ValidateTokenContext>, IOpenIddictServerHandler<ProcessAuthenticationContext>,
    IOpenIddictServerHandler<ProcessSignInContext>, IOpenIddictServerHandler<ApplyTokenResponseContext>,
    IOpenIddictServerHandler<ApplyAuthorizationResponseContext>
{
    public async ValueTask HandleAsync(ValidateTokenContext context)
    {
        // Codes and refresh tokens are single-use children of one authorization; both serialize on its row.
        if (context.Principal is not { } presented || !(presented.HasTokenType(TokenTypeIdentifiers.RefreshToken)
            || presented.HasTokenType(TokenTypeIdentifiers.Private.AuthorizationCode))) return;
        if (!Guid.TryParse(presented.GetAuthorizationId(), out var authorization))
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }
        if (observer is not null) await observer.BeforeLockAsync();
        await transaction.BeginAsync(context.CancellationToken);
        await transaction.LimitLockWaitAsync(context.CancellationToken);
        // The member locks come first; the token request evaluates the member's product access under them, after the DPoP proof is
        // consumed, so a denial is decided and still consumes the proof. Then hold the application row before the authorization: retirement
        // skips locked rows, so the client the issued tokens reference cannot be deleted during code exchange or refresh.
        var owner = await transaction.Db.ClientConnectionsInScope().AsNoTracking().Where(x => x.AuthorizationId == authorization)
            .Select(x => new { x.TenantId, x.ActorId }).SingleOrDefaultAsync(context.CancellationToken);
        if (owner is null || await MemberIssuanceLock.LockAsync(transaction.Db, owner.TenantId, owner.ActorId, context.CancellationToken) is null)
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }
        if (await ClientRegistrationLock.TryAcquireAsync(transaction.Db, context.Transaction.Request!.ClientId!, context.CancellationToken) is null)
        {
            context.Reject(Errors.InvalidClient);
            return;
        }
        // The signed token only selects the lock. Framework entry validation still establishes current authority.
        if (!await transaction.LockAuthorizationAsync(authorization, context.CancellationToken))
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }
        if (observer is not null) await observer.AfterLockAsync();
    }

    public async ValueTask HandleAsync(ProcessAuthenticationContext context)
    {
        var principal = context.ClientAssertionPrincipal;
        if (principal is null) return;
        var limits = options.Assertions;
        var jti = principal.GetClaim(Claims.JwtId);
        var now = time.GetUtcNow();
        var issued = principal.GetCreationDate();
        var expires = principal.GetExpirationDate();
        if (string.IsNullOrEmpty(jti) || jti.Length > limits.MaximumJtiLength || issued is null || expires is null
            || issued > now + limits.MaximumFutureIssue || issued < now - limits.MaximumPastIssue || expires <= now
            || expires < issued || expires - issued > limits.MaximumLifetime)
        {
            context.Reject(Errors.InvalidClient);
            return;
        }
        await transaction.BeginAsync(context.CancellationToken);
        // PostgreSQL arbitrates acceptance and cleanup eligibility, so replica clock offsets cannot reopen a jti.
        var inserted = await transaction.Db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO oauth.client_assertion_uses ("ClientId", "Jti", "ExpiresAt") SELECT {context.ClientId}, {jti}, {expires.Value}
            WHERE {expires.Value} > clock_timestamp() ON CONFLICT DO NOTHING
            """, context.CancellationToken);
        if (inserted != 1) context.Reject(Errors.InvalidClient);
    }

    public async ValueTask HandleAsync(ProcessSignInContext context)
    {
        if (!context.Request.IsRefreshTokenGrantType() && !context.Request.IsAuthorizationCodeGrantType()) return;
        var authentication = context.Transaction.GetProperty<ProcessAuthenticationContext>(typeof(ProcessAuthenticationContext).FullName!)!;
        var presented = context.Request.IsRefreshTokenGrantType() ? authentication.RefreshTokenPrincipal! : authentication.AuthorizationCodePrincipal!;
        var token = presented.GetTokenId() is { } id ? await tokens.FindByIdAsync(id, context.CancellationToken) : null;
        if (token is null || !await tokens.TryRedeemAsync(token, context.CancellationToken)) context.Reject(Errors.InvalidGrant);
    }

    public ValueTask HandleAsync(ApplyTokenResponseContext context) => new(FinalizeAsync(context.Transaction, context.Response));
    public ValueTask HandleAsync(ApplyAuthorizationResponseContext context) => new(FinalizeAsync(context.Transaction, context.Response));

    /// <summary>
    /// Commits the request's authority changes before the adapter writes anything. A success response is issuance: if
    /// the client has gone, nothing is delivered and the transaction rolls back. An error response is a decided denial
    /// whose side effects, such as replay revocation of a family, commit even when the client has gone.
    /// </summary>
    private async Task FinalizeAsync(OpenIddictServerTransaction request, OpenIddictResponse response)
    {
        if (!transaction.InTransaction) return;
        var success = string.IsNullOrEmpty(response.Error);
        var aborted = request.GetHttpRequest()?.HttpContext.RequestAborted ?? CancellationToken.None;
        if (!success && transaction.LockedAuthorizationId is { } locked && transaction.FrameworkChangeSaved)
        {
            if (observer is not null) await observer.BeforeReplayRevocationAsync(aborted);
            await RecordRevocationAsync(locked, request.GetHttpRequest()?.HttpContext);
        }
        await transaction.SaveAsync();
        if (observer is not null) await observer.BeforeCommitAsync(success, aborted);
        if (success) aborted.ThrowIfCancellationRequested();
        await transaction.CommitTransactionAsync();
        if (observer is not null) await observer.AfterCommitAsync();
    }

    /// <summary>
    /// Framework replay handling revoked credentials; announce it so warmed Gateways and ingress see the change. The revocation is an automatic
    /// safeguard: the system actor revokes it, and the connection presenting the token is the credential.
    /// </summary>
    private async Task RecordRevocationAsync(Guid authorization, HttpContext? http)
    {
        var db = transaction.Db;
        var connection = await db.ClientConnectionsInScope().SingleOrDefaultAsync(x => x.AuthorizationId == authorization);
        if (connection is null) return;
        var source = AuditSource.OAuth(await audit.SystemActorAsync(db, CancellationToken.None), connection.TenantId,
            http?.RequestOrigin(), AuditCredentialKind.ClientConnection, connection.ClientConnectionId);
        await revocation.RevokeLockedAsync(connection, source, ConnectionRevocationCause.Replay, CancellationToken.None);
    }
}
