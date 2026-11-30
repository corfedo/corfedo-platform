using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Security;

namespace Corfedo.Host.Commands;

/// <summary>
/// <c>describe-engine-callers --trust-domain TD --output FILE</c>: the SPIFFE IDs engine nodes accept from the platform, as the engine
/// configuration's <c>control_ids</c> (every declared profile that runs Control) and <c>gateway_ids</c> (every declared profile that runs the
/// Gateway). A profile outside the lists cannot reach engines.
/// </summary>
public static class DescribeEngineCallersCommand
{
    public static async Task WriteAsync(string trustDomain, string output, CancellationToken cancellationToken)
    {
        if (!SpiffeIds.IsTrustDomain(trustDomain))
            throw new InvalidOperationException("--trust-domain must be a SPIFFE trust domain: lowercase letters, digits, dots, hyphens and underscores.");
        string[] Ids(PlatformRole role) => [.. PlatformProfiles.Roles.Where(x => x.Value.Contains(role)).Select(x => SpiffeIds.Profile(trustDomain, x.Key)).Order(StringComparer.Ordinal)];
        var callers = new Dictionary<string, string[]> { ["control_ids"] = Ids(PlatformRole.Control), ["gateway_ids"] = Ids(PlatformRole.Gateway) };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(callers, new JsonSerializerOptions { WriteIndented = true }) + "\n", cancellationToken);
    }
}
