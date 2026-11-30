using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Runtime.Scheduling.Events;

using Corfedo.Host.Composition;

namespace Corfedo.Host.Commands;

public sealed record ServingStatusConfiguration
{
    public Guid TenantId { get; init; }
    public long RepositoryId { get; init; }
}

/// <summary><c>serving-status</c>: prints one repository's stored serving state and the installation's failed events as JSON.</summary>
public static class ServingStatusCommand
{
    private static readonly JsonSerializerOptions Output = new()
        { WriteIndented = true, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) } };

    public static async Task RunAsync(string configurationPath, CancellationToken ct)
    {
        var configuration = JsonSerializer.Deserialize<ServingStatusConfiguration>(await File.ReadAllTextAsync(configurationPath, ct));
        if (configuration is null || configuration.TenantId == Guid.Empty || configuration.RepositoryId <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "Serving status requires a tenant and canonical repository ID.");
        var (report, failedEvents) = await OperatorCommand.RunAsync("serving-status", _ => { }, async invocation =>
        {
            var report = await invocation.InvokeAsync(new ReadServingStatus { TenantId = configuration.TenantId, RepositoryId = configuration.RepositoryId }, ct);
            // The count runs inside the operator process's output redirection, so stdout contains only the status document.
            var connection = PlatformConfiguration.FromEnvironment().DeploymentLogin("the deployment credential for serving-status");
            await using var events = FailedEvents.Open(connection, Corfedo.Generated.Subscriptions.Create());
            return (report, (await events.GetRequiredService<FailedEvents>().CountAsync(ct)).Values.Sum());
        }, ct);
        var document = JsonSerializer.SerializeToNode(report, Output)!.AsObject();
        // Installation-wide; list them with the failed-events command.
        document["FailedEvents"] = failedEvents;
        Console.WriteLine(document.ToJsonString(Output));
    }
}
