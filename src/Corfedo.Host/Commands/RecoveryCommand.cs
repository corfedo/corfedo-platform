using Corfedo.Features.Access.Setup;
using Corfedo.Features.Access.Setup.Recovery;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Hosting;

using Corfedo.Host.Composition;

namespace Corfedo.Host.Commands;

/// <summary>
/// <c>recovery issue [--workspace SLUG]</c>: issues a single-use recovery URL for the workspace at the address, or for the installation's only
/// workspace. Only the URL goes to stdout; the token travels in its fragment, which browsers do not send to servers.
/// </summary>
public static class RecoveryCommand
{
    public static async Task IssueAsync(string? slug, CancellationToken cancellationToken)
    {
        var hosting = Settings.Bind<HostingOptions>(PlatformConfiguration.FromEnvironment(), required: true);
        var issued = await OperatorCommand.RunAsync("recovery issue", _ => { }, async invocation =>
        {
            var workspace = await invocation.InvokeAsync(new ResolveOperatorWorkspace { Slug = slug }, cancellationToken);
            return await invocation.InvokeAsync(new IssueRecovery { TenantId = workspace.TenantId, Slug = workspace.Slug }, cancellationToken);
        }, cancellationToken);
        Console.Out.WriteLine(new Uri(hosting.WorkspaceOrigin(issued.Slug), "/setup#recovery=" + issued.Token).AbsoluteUri);
    }
}
