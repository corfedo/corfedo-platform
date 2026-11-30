using Corfedo.Contracts.Identity;
using Corfedo.Features.Access.Setup;
using Corfedo.Identity.NetworkPolicies;

namespace Corfedo.Host.Commands;

/// <summary>
/// <c>network-policy status|clear [--workspace SLUG]</c>: shows or removes the network list of the workspace at the address, or of the
/// installation's only workspace. <c>clear</c> is the lockout recovery when no administrator can reach the workspace to change the list: it
/// removes the list at the revision it has just read, so a list changed in between is refused rather than removed unseen.
/// </summary>
public static class NetworkPolicyCommand
{
    public static async Task RunAsync(string action, string? slug, CancellationToken cancellationToken)
    {
        var command = $"network-policy {action}";
        var lines = await OperatorCommand.RunAsync<string[]>(command, _ => { }, async invocation =>
        {
            var workspace = await invocation.InvokeAsync(new ResolveOperatorWorkspace { Slug = slug }, cancellationToken);
            var policy = await invocation.InvokeAsync(new OperatorGetNetworkPolicy { TenantId = workspace.TenantId }, cancellationToken);
            if (policy.Networks is null)
                return [action == "clear" ? $"Workspace {workspace.Slug} has no network list. Nothing changed." : $"Workspace {workspace.Slug} can be used from any network."];
            if (action == "status")
                return [$"Workspace {workspace.Slug} can be used only from these networks:", .. Indented(policy)];
            await invocation.InvokeAsync(new OperatorClearNetworkPolicy { TenantId = workspace.TenantId, ExpectedRevision = policy.Revision }, cancellationToken);
            return [$"Workspace {workspace.Slug} can be used from any network again. The removed list:", .. Indented(policy)];
        }, cancellationToken);
        foreach (var line in lines) Console.WriteLine(line);
    }

    private static IEnumerable<string> Indented(NetworkPolicyView policy) => policy.Networks!.Select(x => "  " + x);
}
