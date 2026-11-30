using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Scheduling.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Host.Tests.Architecture;

/// <summary>
/// Hosted services do their work once the host has started (<see cref="StartedBackgroundService"/>, <see cref="StartedTask"/>), when Corfedo
/// Work dispatches. Only the services listed here start with the host, because requests and consumers read the state they
/// load; they reach no operation or publisher. Recurring work on shared data is a Corfedo Work job, so every
/// started-phase service is listed with the reason it is not one.
/// </summary>
[Trait("Category", "Unit")]
public sealed class HostedServicePhaseTests
{
    private static readonly Dictionary<string, string> StartPhase = new()
    {
        ["Corfedo.Runtime.Changes.ChangeFeedListener"] = "wakes the snapshot stores below on committed changes",
        ["Corfedo.Runtime.Hosting.WorkspaceHosts"] = "loads the workspace hosts every request is admitted by",
        ["Corfedo.Features.Search.State.RoutingStore"] = "loads the search routing Gateway reads serve from",
        ["Corfedo.Features.Search.State.NodeStore"] = "loads the search node authority Gateway reads serve from",
        ["Corfedo.Host.Process.CertificateExpiry"] = "reports certificate expiry in readiness",
    };

    // Process-local state or connections, startup reconciliation, Work's own dispatch, or recurring work in a role whose login cannot host
    // Corfedo Work.
    private static readonly Dictionary<string, string> StartedPhase = new()
    {
        ["Corfedo.Runtime.Scheduling.WorkDispatch"] = "starts Corfedo Work's dispatch in this process",
        ["Corfedo.Runtime.Scheduling.Events.FailedEventCount"] = "holds this process's last failed event count for readiness, which probes never count",
        ["Corfedo.Channel.Integrations.Slack.SocketMode.SlackSocketSupervisor"] = "holds this process's Slack Socket Mode connections",
        ["Corfedo.Features.Search.History.GatewayReadCompletedRecorder"] = "records this process's queued read events, which exist only in memory",
        ["Corfedo.Features.Integrations.Slack.SlackDeploymentAppRows"] = "reconciles the deployment apps' rows with this process's configuration once at start",
        ["Corfedo.Features.Integrations.Teams.TeamsDeploymentAppRows"] = "reconciles the deployment apps' rows with this process's configuration once at start",
        ["Corfedo.Identity.OAuth.Issuer.OAuthMaintenanceService"] = "OAuth maintenance on the issuer, whose login cannot host Corfedo Work; replica-safe and bounded",
    };

    private static readonly Type[] Publishers =
        [typeof(OperationInvoker), typeof(IGateway), typeof(PlatformEvents), typeof(IServiceScopeFactory), typeof(IServiceProvider)];

    private static IEnumerable<Type> HostedServices => AreaMap.Types.Where(type => type is { IsClass: true, IsAbstract: false }
        && typeof(IHostedService).IsAssignableFrom(type));

    [Fact]
    public void Hosted_services_start_their_work_once_the_host_has_started()
    {
        var early = HostedServices.Where(type => !typeof(StartedBackgroundService).IsAssignableFrom(type) && !typeof(StartedTask).IsAssignableFrom(type)
            && !StartPhase.ContainsKey(type.FullName!)).Select(type => type.FullName).Order().ToArray();
        Assert.True(early.Length == 0, "Hosted services that start with the host; derive from StartedBackgroundService or StartedTask:\n"
            + string.Join('\n', early));
    }

    [Fact]
    public void Started_phase_services_are_listed_with_the_reason_they_are_not_Work_jobs()
    {
        var started = HostedServices.Where(type => typeof(StartedBackgroundService).IsAssignableFrom(type) || typeof(StartedTask).IsAssignableFrom(type))
            .Select(type => type.FullName!).Order().ToArray();
        Assert.Equal(StartedPhase.Keys.Order(), started);
    }

    [Fact]
    public void Start_phase_services_reach_no_operation_or_publisher()
    {
        var services = HostedServices.Where(type => StartPhase.ContainsKey(type.FullName!)).ToArray();
        Assert.Equal(StartPhase.Keys.Order(), services.Select(type => type.FullName!).Order());
        var operations = AreaMap.ProductOperations.ToHashSet();
        var findings = services.SelectMany(type => type.GetConstructors().SelectMany(constructor => constructor.GetParameters())
                .Where(parameter => Publishers.Contains(parameter.ParameterType)).Select(parameter => $"{type.FullName} takes {parameter.ParameterType.Name}")
            .Concat(AreaMap.Constructed(type).Where(operations.Contains).Distinct().Select(request => $"{type.FullName} invokes {request.Name}")))
            .Order().ToArray();
        Assert.True(findings.Length == 0, "Start-phase services that reach operations or publishers:\n" + string.Join('\n', findings));
    }
}
