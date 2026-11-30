namespace Corfedo.Features.Integrations.Links;

/// <summary>
/// The callback every provider's sign-in for an account link returns to. A tenant app's is on its workspace's origin; a deployment app of a
/// multi-tenant deployment returns to the finder origin, which forwards the browser to the workspace named in the state (<see
/// cref="Ingress.LinkCallbackEndpoint"/>).
/// </summary>
public static class LinkAddresses
{
    public const string CallbackPath = "/link/callback";

    public static Uri Callback(Uri origin) => new(origin, CallbackPath);
}
