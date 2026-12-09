using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using Authorization = OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreAuthorization<System.Guid>;
using Token = OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreToken<System.Guid>;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>
/// The issuer's authorization manager. The framework revokes an authorization when a used code or refresh token is presented again and only
/// logs a failed revocation; both outcomes are noted on the request's <see cref="OAuthRequestTransaction"/>, which ignores them outside an open
/// request transaction.
/// </summary>
internal sealed class IssuerAuthorizationManager(IOpenIddictAuthorizationCache<Authorization> cache,
    ILogger<OpenIddictAuthorizationManager<Authorization>> logger, IOptionsMonitor<OpenIddictCoreOptions> options,
    IOpenIddictAuthorizationStore<Authorization> store, OAuthRequestTransaction transaction)
    : OpenIddictAuthorizationManager<Authorization>(cache, logger, options, store)
{
    public override async ValueTask<bool> TryRevokeAsync(Authorization authorization, CancellationToken cancellationToken = default)
    {
        var valid = await HasStatusAsync(authorization, OpenIddictConstants.Statuses.Valid, cancellationToken);
        var revoked = await base.TryRevokeAsync(authorization, cancellationToken);
        if (!revoked) transaction.NoteFrameworkWriteFailure("The authorization could not be revoked.");
        else if (valid) transaction.NoteFrameworkRevocation(authorization.Id);
        return revoked;
    }
}

/// <summary>
/// The issuer's token manager. The framework only logs a failed redemption or a failed revocation of an authorization's tokens; the failure is
/// noted on the request's <see cref="OAuthRequestTransaction"/>, which ignores it outside an open request transaction.
/// </summary>
internal sealed class IssuerTokenManager(IOpenIddictTokenCache<Token> cache,
    ILogger<OpenIddictTokenManager<Token>> logger, IOptionsMonitor<OpenIddictCoreOptions> options,
    IOpenIddictTokenStore<Token> store, OAuthRequestTransaction transaction)
    : OpenIddictTokenManager<Token>(cache, logger, options, store)
{
    public override async ValueTask<bool> TryRedeemAsync(Token token, CancellationToken cancellationToken = default)
    {
        var redeemed = await base.TryRedeemAsync(token, cancellationToken);
        if (!redeemed) transaction.NoteFrameworkWriteFailure("The token could not be redeemed.");
        return redeemed;
    }

    public override async ValueTask<long> RevokeByAuthorizationIdAsync(string identifier, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.RevokeByAuthorizationIdAsync(identifier, cancellationToken);
        }
        catch (Exception error)
        {
            transaction.NoteFrameworkWriteFailure("The authorization's tokens could not be revoked.", error);
            throw;
        }
    }
}
