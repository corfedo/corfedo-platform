using Corfedo.Runtime.Hosting;
using Corfedo.Work;

namespace Corfedo.Runtime.Scheduling;

/// <summary>
/// Starts Corfedo Work's dispatch once the host has started, so job handlers find every hosted service started. The Corfedo Work host's own
/// start, earlier, verifies the schema and stores definitions, so publishers can request jobs before dispatch starts.
/// </summary>
internal sealed class WorkDispatch(IWorkHost work) : StartedTask
{
    protected override Task RunAsync(CancellationToken cancellationToken) => work.StartAsync(cancellationToken);
}
