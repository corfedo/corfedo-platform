using System.Text.Json;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.OAuth.ClientMetadata;

/// <summary>
/// The security-relevant registration of a metadata document client, pinned to each grant at authorization (with the document hash) in
/// the framework authorization's properties. Code exchange and refresh compare it with the client's current registration.
/// </summary>
internal sealed record ClientSecurityProfile
{
    internal const string Property = "cimd_profile";

    public required string AuthenticationMethod { get; init; }
    public required bool Dpop { get; init; }

    public static async Task<ClientSecurityProfile> CurrentAsync(IOpenIddictApplicationManager applications, object application, CancellationToken cancellationToken) =>
        new()
        {
            AuthenticationMethod = await applications.HasClientTypeAsync(application, ClientTypes.Public, cancellationToken)
                ? ClientAuthenticationMethods.None : ClientAuthenticationMethods.PrivateKeyJwt,
            Dpop = await applications.HasRequirementAsync(application, Requirements.Prefixes.Feature + "dpop", cancellationToken)
        };

    /// <summary>Records the client's current profile and document hash on a new authorization.</summary>
    public static async Task PinAsync(IOpenIddictApplicationManager applications, object application, OpenIddictAuthorizationDescriptor authorization,
        CancellationToken cancellationToken)
    {
        authorization.Properties[Property] = JsonSerializer.SerializeToElement(await CurrentAsync(applications, application, cancellationToken));
        if ((await applications.GetPropertiesAsync(application, cancellationToken)).TryGetValue(ClientMetadataResolution.HashProperty, out var hash))
            authorization.Properties[ClientMetadataResolution.HashProperty] = hash;
    }

    /// <summary>The profile pinned to an authorization; null when none was recorded.</summary>
    public static async Task<ClientSecurityProfile?> PinnedAsync(IOpenIddictAuthorizationManager authorizations, Guid authorizationId, CancellationToken cancellationToken) =>
        await authorizations.FindByIdAsync(authorizationId.ToString("D"), cancellationToken) is { } entry
        && (await authorizations.GetPropertiesAsync(entry, cancellationToken)).TryGetValue(Property, out var stored)
            ? stored.Deserialize<ClientSecurityProfile>() : null;

    /// <summary>
    /// Whether a grant authorized under this profile stays usable under <paramref name="current"/>: the authentication method must be
    /// unchanged, and a DPoP requirement added since authorization needs a new authorization. A requirement the document dropped stays
    /// with the grant.
    /// </summary>
    public bool Admits(ClientSecurityProfile current) => current.AuthenticationMethod == AuthenticationMethod && (Dpop || !current.Dpop);
}
