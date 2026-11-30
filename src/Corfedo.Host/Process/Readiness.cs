using Corfedo.Contracts.Hosting;
using Corfedo.Runtime.Hosting;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.AspNetCore.Mvc;

namespace Corfedo.Host.Process;

/// <summary>
/// The health endpoints of every process. <c>/health/live</c> answers while the process runs. <c>/health/ready</c> reads the
/// <see cref="IReadinessContribution"/>s the composed components registered. A contribution that makes the process unready answers 503, with
/// the named details of the unready contributions when they have any (<c>certificates</c>). A ready process answers its profile, its roles
/// and the informational details, <c>unservedJobs</c> and <c>failedEvents</c>, which are null where no component reports them.
/// Both answer requests that reach the process directly, as probes and health checks do. A request to a path under <c>/health</c> that a
/// trusted proxy forwarded (<see cref="PublicHosting.ForwardedByTrustedProxy(HttpContext)"/>) receives an empty 404, whatever its method and
/// whether or not the path names an endpoint.
/// </summary>
public sealed class Readiness : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        // After trusted forwarding has classified the request and before the endpoint routing selected runs, so that neither the method nor
        // the form of the path (letter case, a trailing slash) changes the answer to a forwarded request.
        component.Use(Stages.OAuth, application => application.Use((context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/health") || !context.ForwardedByTrustedProxy())
                return next(context);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }));
        component.Endpoints(endpoints =>
        {
            endpoints.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
            endpoints.MapGet("/health/ready", async ([FromServices] IEnumerable<IReadinessContribution> contributions, IComposition composition,
                CancellationToken cancellationToken) =>
            {
                var results = new List<ReadinessResult>();
                foreach (var contribution in contributions)
                    results.Add(await contribution.ReadAsync(cancellationToken));
                if (results.Any(result => result.Unready))
                {
                    var failures = results.Where(result => result.Unready && result.Name is not null).ToArray();
                    if (failures.Length == 0)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    var unready = new Dictionary<string, object?> { ["status"] = "unready" };
                    foreach (var failure in failures) unready[failure.Name!] = failure.Detail;
                    return Results.Json(unready, statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                var ready = new Dictionary<string, object?>
                {
                    ["status"] = "ready", ["profile"] = composition.Profile?.Name, ["roles"] = composition.Roles.Select(role => role.Name),
                    ["unservedJobs"] = null, ["failedEvents"] = null
                };
                foreach (var result in results.Where(result => result.Name is not null))
                    ready[result.Name!] = result.Detail;
                return Results.Ok(ready);
            });
        });
    }
}
