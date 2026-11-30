using Corfedo.Work;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Scheduling;

/// <summary>
/// Logs Corfedo Work's incidents: a warning when one opens and information when it resolves. Corfedo Work delivers each event to one
/// process of the installation, so the log has one entry per event.
/// </summary>
public sealed class WorkIncidentLog(ILogger<WorkIncidentLog> logger) : IWorkIncidentHandler
{
    public ValueTask OpenedAsync(WorkIncident incident, CancellationToken cancellationToken)
    {
        logger.IncidentOpened(incident.Kind, Target(incident), incident.Job?.Value, incident.OpenedAt);
        return ValueTask.CompletedTask;
    }

    public ValueTask ResolvedAsync(WorkIncident incident, CancellationToken cancellationToken)
    {
        logger.IncidentResolved(incident.Kind, Target(incident), incident.OpenedAt, incident.ResolvedAt);
        return ValueTask.CompletedTask;
    }

    // The definition with its subject, or the date set.
    private static string Target(WorkIncident incident) => incident.DateSet is { } dateSet ? $"date set {dateSet}"
        : incident.Subject is { } subject ? $"{incident.Definition} {subject}" : incident.Definition ?? "";
}

internal static partial class WorkIncidentLogMessages
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Work incident {Kind} opened for {Target} (job {Job}) at {OpenedAt}.")]
    internal static partial void IncidentOpened(this ILogger logger, WorkIncidentKind kind, string target, Guid? job, DateTimeOffset openedAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Work incident {Kind} for {Target}, opened at {OpenedAt}, resolved at {ResolvedAt}.")]
    internal static partial void IncidentResolved(this ILogger logger, WorkIncidentKind kind, string target, DateTimeOffset openedAt, DateTimeOffset? resolvedAt);
}
