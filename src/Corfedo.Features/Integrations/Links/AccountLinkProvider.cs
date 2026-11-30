using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;

namespace Corfedo.Features.Integrations.Links;

/// <summary>
/// A provider's sign-in for linking an external account, such as Sign in with Slack through the installation's app. Linking is unavailable
/// for a provider without a registered implementation.
/// </summary>
public interface IAccountLinkProvider
{
    IntegrationProvider Provider { get; }

    /// <summary>The provider's authorization address for one attempt: the state is the attempt ID, the challenge the S256 of its verifier.</summary>
    ValueTask<Uri> AuthorizationUrlAsync(AccountLinkInstallation installation, Guid state, string codeChallenge, CancellationToken cancellationToken);

    /// <summary>Exchanges the authorization code with the verifier; null when the provider rejects the code or cannot be reached.</summary>
    ValueTask<AccountLinkIdentity?> ConfirmAsync(AccountLinkInstallation installation, string code, string codeVerifier, CancellationToken cancellationToken);

    /// <summary>Records, in the transaction that creates <paramref name="link"/> from the request <paramref name="requestId"/>, what the
    /// provider keeps of it.</summary>
    Task LinkedAsync(CorfedoDbContext db, IntegrationAccountLink link, Guid requestId, CancellationToken cancellationToken);
}

public sealed record AccountLinkInstallation
{
    public required Guid InstallationId { get; init; }
    public required Guid AppId { get; init; }
    public required string ExternalWorkspaceId { get; init; }
}

/// <summary>The external account the provider authenticated, by its stable user ID, and the workspace it belongs to.</summary>
public sealed record AccountLinkIdentity
{
    public required string ExternalUserId { get; init; }
    public required string ExternalWorkspaceId { get; init; }
}
