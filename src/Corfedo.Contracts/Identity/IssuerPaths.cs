namespace Corfedo.Contracts.Identity;

/// <summary>
/// The issuer's public paths on every workspace origin. Ingress routes <see cref="Prefix"/> and the metadata documents under
/// <c>/.well-known</c> to the issuer; clients find the protocol endpoints through that metadata.
/// </summary>
public static class IssuerPaths
{
    /// <summary>The prefix of every issuer path except the metadata documents, which RFC 8414 places under <c>/.well-known</c>.</summary>
    public const string Prefix = "/oauth";
    public const string Authorize = Prefix + "/authorize";
    public const string Token = Prefix + "/token";
    public const string KeySet = Prefix + "/jwks";
    /// <summary>The prefix of the sign-in callbacks that upstream identity providers redirect to (<see cref="SignInSchemes.CallbackPath"/>).</summary>
    public const string CallbackPrefix = Prefix + "/callback";

    /// <summary>The protocol endpoints. Unlike the sign-in callbacks, they serve credentials and stay served on alias hosts.</summary>
    public static readonly IReadOnlyList<string> Protocol = [Authorize, Token, KeySet];
}
