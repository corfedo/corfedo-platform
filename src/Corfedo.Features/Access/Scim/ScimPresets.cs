using Corfedo.Data.Entities.Identity;

namespace Corfedo.Features.Access.Scim;

/// <summary>
/// The provisioning presets: which sign-in templates can have a directory and the one SCIM attribute that yields a directory user's identity
/// key. Entra ID sends the user's object ID as <c>externalId</c>, keyed like its object-ID sign-in mapping as <c>{tid}/{oid}</c> with the
/// tenant from the connection's issuer. Okta and generic providers send their user ID, the OIDC <c>sub</c>, as <c>externalId</c>. Authentik sends
/// the user's hashed ID, its default OIDC <c>sub</c> ("Based on the User's hashed ID").
/// </summary>
internal static class ScimPresets
{
    /// <summary>Why a connection's working revision cannot have a directory; null when it can.</summary>
    public static string? Refusal(SignInTemplate template, SignInSubjectMapping mapping, string issuer) => template switch
    {
        SignInTemplate.EntraId when mapping != SignInSubjectMapping.EntraObjectId =>
            "An Entra ID connection needs the object ID mapping before it can have a directory: Entra ID's sub differs for each application and no SCIM attribute carries it.",
        SignInTemplate.EntraId when EntraTenant(issuer) is null =>
            "An Entra ID directory needs the connection's issuer for one Entra tenant, not a multi-tenant issuer.",
        SignInTemplate.EntraId or SignInTemplate.Okta or SignInTemplate.Authentik or SignInTemplate.Generic => null,
        _ => "This sign-in provider has no provisioning preset."
    };

    /// <summary>The identity key a directory user with this <c>externalId</c> describes; null when the value cannot be one.</summary>
    public static string? Subject(ScimDirectory directory, string? externalId)
    {
        if (string.IsNullOrEmpty(externalId) || externalId.Length > 512) return null;
        return directory.SubjectMapping switch
        {
            SignInSubjectMapping.EntraObjectId => EntraTenant(directory.Issuer) is { } tenant && Guid.TryParse(externalId, out var objectId)
                ? $"{tenant:D}/{objectId:D}" : null,
            _ => externalId
        };
    }

    // Entra ID's tenant-specific issuers name the tenant ID as the first path segment (login.microsoftonline.com/{tid}/v2.0, sts.windows.net/{tid}/).
    private static Guid? EntraTenant(string issuer) =>
        Uri.TryCreate(issuer, UriKind.Absolute, out var uri) && uri.Segments is [_, var first, ..] && Guid.TryParse(first.TrimEnd('/'), out var tenant)
            ? tenant : null;
}
