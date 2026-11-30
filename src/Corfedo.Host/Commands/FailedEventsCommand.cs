using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Host.Commands;

/// <summary>
/// Selects failed events: a subscription key, with job IDs for a rerun or discard and, for a list, the page size and the cursor that ended the
/// previous page.
/// </summary>
public sealed record FailedEventsQuery
{
    public string? Subscription { get; init; }
    public int Limit { get; init; } = 50;
    public FailedEventsCursor? After { get; init; }
    public Guid[] Jobs { get; init; } = [];
}

/// <summary>Where a page of a subscription's failed events ended: the end time and job of its last event.</summary>
public sealed record FailedEventsCursor
{
    public required DateTimeOffset EndedAt { get; init; }
    public required Guid Job { get; init; }
}

/// <summary>
/// Lists, reruns and discards failed events: subscription jobs that failed or timed out, which Corfedo Work keeps until they are handled.
/// Without a subscription, <c>list</c> counts the failed events of every subscription; with one it lists them newest first, a page at a time,
/// and prints the cursor of the next page. An operator fixes the cause, then reruns the failed events by ID, each with fresh attempts, or
/// discards them. Event content is not shown.
/// </summary>
public static class FailedEventsCommand
{
    private static readonly JsonSerializerOptions Output = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static async Task RunAsync(string action, string configurationPath, CancellationToken ct)
    {
        var query = JsonSerializer.Deserialize<FailedEventsQuery>(await File.ReadAllTextAsync(configurationPath, ct))
            ?? throw new OperationFailure(FailureCode.InvalidArgument, "Failed events require a query document.");
        if (action != "list" && (query.Subscription is null || query.Jobs.Length == 0))
            throw new OperationFailure(FailureCode.InvalidArgument, "Rerunning or discarding failed events requires a subscription and job IDs.");
        var connection = PlatformConfiguration.FromEnvironment().DeploymentLogin("the deployment credential for failed events");
        await SchemaMigration.AssertCompatibleAsync(connection, ct);
        await SchemaMigration.RequireDeploymentCredentialAsync(connection, "failed-events " + action, ct);
        await using var provider = FailedEvents.Open(connection, Corfedo.Generated.Subscriptions.Create());
        var events = provider.GetRequiredService<FailedEvents>();
        var ids = query.Jobs.Select(x => new JobId(x));
        object result = (action, query.Subscription) switch
        {
            ("rerun", { } subscription) => (await events.RerunAsync(subscription, ids, ct)).Select(x => new { Job = x.Job.Value, x.Outcome }),
            ("discard", { } subscription) => (await events.DiscardAsync(subscription, ids, ct)).Select(x => new { Job = x.Job.Value, x.Outcome }),
            (_, { } subscription) => Page(await events.ListAsync(subscription, query.Limit,
                query.After is { } after ? new FailedJobCursor(after.EndedAt, new JobId(after.Job)) : null, ct)),
            _ => new { Subscriptions = (await events.CountAsync(ct)).OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new { Subscription = x.Key, Failed = x.Value }) }
        };
        Console.WriteLine(JsonSerializer.Serialize(result, Output));
    }

    private static object Page(FailedJobPage page) => new
    {
        Events = page.Jobs.Select(x => new { Job = x.Job.Value, x.Outcome, x.Reason, x.EndedAt, x.Attempts, x.ArgsVersion }),
        Next = page.Next is { } next ? new FailedEventsCursor { EndedAt = next.EndedAt, Job = next.Job.Value } : null
    };
}
