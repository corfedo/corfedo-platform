using Corfedo.Contracts.Hosting;

namespace Corfedo.Features.Integrations.Ingress;

/// <summary>
/// The finder's forwarding of a provider's browser callback in a multi-tenant deployment. A deployment app's redirect URLs are on the finder
/// origin, and the state of its OAuth or consent request is the workspace slug, a dot and the attempt's ID.
/// </summary>
public static class CallbackForwarding
{
    /// <summary>The state of an attempt: on the finder origin, where <paramref name="shared"/> callbacks of a deployment app return, it
    /// names the workspace too.</summary>
    public static string State(bool shared, string slug, string attempt) => shared ? slug + "." + attempt : attempt;

    /// <summary>
    /// The same path on the workspace origin the state names, with the state reduced to the attempt's ID and the other parameters kept. Null when
    /// the state names no workspace.
    /// </summary>
    public static Uri? Forward(IWorkspaceOrigins workspaces, string path, IEnumerable<KeyValuePair<string, string>> query)
    {
        var fields = query.ToList();
        if (fields.Count(x => x.Key == "state") != 1) return null;
        var state = fields.Single(x => x.Key == "state").Value.Split('.', 2);
        if (state is not [{ Length: > 0 and <= 63 } slug, { Length: > 0 and <= 64 } attempt] || workspaces.Find(slug) is not { } origin) return null;
        return new Uri(new Uri(origin, path) + "?" + string.Join('&', fields.Select(x =>
            Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Key == "state" ? attempt : x.Value))));
    }
}
