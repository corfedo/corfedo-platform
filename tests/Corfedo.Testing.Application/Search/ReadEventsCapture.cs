using Corfedo.Features.Search.History;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Corfedo.Testing.Application.Search;

public static class ReadEventsCapture
{
    public static ReadEvents Capture() => new();
    public static async Task DrainAsync(IServiceProvider services, Corfedo.Runtime.Execution.OperationInvoker destination, ReadEvents capture)
    {
        var batch = new List<GatewayReadCompleted>(); while (capture.Messages.TryDequeue(out var message)) batch.Add(message);
        var publisher = services.GetRequiredService<GatewayReadCompletedPublisher>();
        await GatewayReadCompletedRecorder.RecordAsync(batch.ToArray(), destination, publisher, default);
        Assert.Equal(0, publisher.ReservedBytes); Assert.Equal(0, publisher.FailedBatches);
    }
}
