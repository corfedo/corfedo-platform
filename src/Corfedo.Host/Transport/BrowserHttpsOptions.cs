using Corfedo.Contracts.Configuration;

namespace Corfedo.Host.Transport;

/// <summary>
/// The optional browser HTTPS listener of Web and the issuer (<c>Browser:Https</c>): a TCP port with the PEM certificate and key files it
/// serves. Without a port the listener is not opened.
/// </summary>
public sealed record BrowserHttpsOptions : ISettings
{
    public static string Section => "Browser:Https";

    public int? Port { get; init; }
    public string? Certificate { get; init; }
    public string? Key { get; init; }

    public void Validate()
    {
        if (Port is not { } port) return;
        if (port is < 1 or > 65535)
            throw new InvalidOperationException("Browser:Https:Port must be a valid TCP port.");
        if (string.IsNullOrEmpty(Certificate))
            throw new InvalidOperationException("Browser:Https:Port requires Browser:Https:Certificate.");
        if (string.IsNullOrEmpty(Key))
            throw new InvalidOperationException("Browser:Https:Port requires Browser:Https:Key.");
    }
}
