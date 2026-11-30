using System.Collections.Frozen;
using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Execution;

/// <summary>The operation owners whose handlers this process hosts. Steps and system operations run only for them.</summary>
public sealed class HostedOwners(IEnumerable<PlatformRole> owners)
{
    private readonly FrozenSet<PlatformRole> _owners = owners.ToFrozenSet();
    public bool Contains(PlatformRole owner) => _owners.Contains(owner);
    public IReadOnlyCollection<PlatformRole> Owners => _owners;
}

/// <summary>The configuration and wire names of the platform roles.</summary>
public static class PlatformRoles
{
    public static string Name(PlatformRole role) => role switch
    {
        PlatformRole.AiApi => "ai-api", PlatformRole.AiExecutor => "ai-executor", PlatformRole.AiScripts => "ai-scripts",
        _ => role.ToString().ToLowerInvariant()
    };

    public static PlatformRole? Parse(string name) =>
        Enum.GetValues<PlatformRole>().Cast<PlatformRole?>().SingleOrDefault(role => Name(role!.Value) == name);

    /// <summary>
    /// Whether <paramref name="address"/> is a remote owner's address: <c>https://host:port/</c> for one address, <c>dns:///host:port</c> to
    /// balance across every address of the name over TLS, or <c>http://host:port/</c> for one address on a hop that a mesh or the network protects.
    /// </summary>
    public static bool IsRemoteAddress(Uri address) => Direct(address) || Balanced(address);

    private static bool Direct(Uri address) => address.Scheme is "https" or "http" && string.IsNullOrEmpty(address.UserInfo)
        && address.AbsolutePath == "/" && string.IsNullOrEmpty(address.Query) && string.IsNullOrEmpty(address.Fragment);

    private static bool Balanced(Uri address)
    {
        if (address.Scheme != "dns" || address.Authority.Length != 0 || !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
            return false;
        var target = address.AbsolutePath.TrimStart('/');
        var separator = target.LastIndexOf(':');
        return separator > 0 && address.AbsolutePath.Length == target.Length + 1 && target.IndexOfAny(['/', ':']) == separator
            && ushort.TryParse(target[(separator + 1)..], out var port) && port != 0;
    }
}
