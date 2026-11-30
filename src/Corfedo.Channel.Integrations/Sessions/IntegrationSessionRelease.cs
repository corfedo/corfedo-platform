using Corfedo.Runtime.Execution;
using Corfedo.Work;

namespace Corfedo.Channel.Integrations.Sessions;

public sealed record ReleaseIntegrationSessions;

/// <summary>The integrations role's release of sessions no delivery will end, every <see cref="Interval"/>.</summary>
public static class IntegrationSessionRelease
{
    // A run every interval leaves a terminal job each time, so ended jobs are kept for a day instead of the host's default.
    public static readonly JobDefinition<ReleaseIntegrationSessions> Definition = JobDefinition.Create<ReleaseIntegrationSessions>("integrations.session-release",
        revision: 2, policy: new() { Retention = TimeSpan.FromDays(1) });

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Releases sessions held by a request without a delivery past its time, and those of failed deliveries whose run has ended or was purged, each
/// in its tenant (<see cref="ListReleasableIntegrationSessions"/>). A release is idempotent, so a superseded run needs no fence.
/// </summary>
public sealed class IntegrationSessionReleaseExecutor(OperationInvoker destination) : IJobHandler<ReleaseIntegrationSessions>
{
    public async ValueTask<JobDisposition> RunAsync(ReleaseIntegrationSessions args, JobRun run, CancellationToken cancellationToken)
    {
        foreach (var held in await destination.InvokeSystemAsync(new ListReleasableIntegrationSessions(), cancellationToken: cancellationToken))
            await destination.InvokeSystemAsync(new ReleaseIntegrationSession { Session = held.Session, InboundId = held.InboundId },
                cancellationToken);
        return JobResult.Completed;
    }
}
