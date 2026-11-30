using Corfedo.Runtime.Hosting;
using Corfedo.Work;

namespace Corfedo.Runtime.Scheduling;

/// <summary>
/// Reports, under <c>unservedJobs</c>, the job definitions with an open <see cref="WorkIncidentKind.Unserved"/> incident: due work that no
/// process able to run it has served for longer than Corfedo Work's grace. They leave the process ready, since another release or role may
/// serve them.
/// </summary>
public sealed class UnservedIncidents(IncidentOperations incidents) : IReadinessContribution
{
    public async ValueTask<ReadinessResult> ReadAsync(CancellationToken cancellationToken)
    {
        var unserved = new SortedSet<string>(StringComparer.Ordinal);
        WorkIncidentCursor? after = null;
        do
        {
            var page = await incidents.GetIncidentsAsync(openOnly: true, limit: IncidentOperations.MaximumIncidents, after: after,
                cancellationToken: cancellationToken);
            unserved.UnionWith(page.Incidents.Where(x => x.Kind == WorkIncidentKind.Unserved && x.Definition is not null).Select(x => x.Definition!));
            after = page.Next;
        } while (after is not null);
        return new() { Name = "unservedJobs", Detail = unserved.ToArray() };
    }
}
