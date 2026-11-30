using Corfedo.Contracts.Configuration;

namespace Corfedo.Contracts.Access;

/// <summary>The installation's setup (<c>Access:Setup</c>): the setup secret and the account service deployed with the installation.</summary>
public sealed record AccessSetupOptions : ISettings
{
    public static string Section => "Access:Setup";

    /// <summary>The file holding the installation's setup secret (<c>Access:Setup:SecretFile</c>); without it setup cannot start.</summary>
    public string? SecretFile { get; init; }
    /// <summary>The account service deployed with the installation (<c>Access:Setup:BundledProvider</c>), offered as a setup template.</summary>
    public BundledAccountService? BundledProvider { get; init; }

    public void Validate()
    {
        if (BundledProvider is { } bundled && (bundled.Issuer is not { IsAbsoluteUri: true, Scheme: "https" } || string.IsNullOrEmpty(bundled.ClientId)
            || string.IsNullOrEmpty(bundled.ClientSecretFile) || !Path.IsPathFullyQualified(bundled.ClientSecretFile)))
            throw new InvalidOperationException("Access:Setup:BundledProvider requires an HTTPS Issuer, a ClientId and an absolute ClientSecretFile.");
    }
}

/// <summary>
/// The issuer, client ID and client secret file of the account service an installation deploys with the platform
/// (<c>Access:Setup:BundledProvider:Issuer</c>, <c>:ClientId</c> and <c>:ClientSecretFile</c>; all three or none). Setup offers it as the
/// bundled sign-in template and fills the connection from it; the secret never reaches the browser.
/// </summary>
public sealed record BundledAccountService
{
    public required Uri Issuer { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecretFile { get; init; }
}
