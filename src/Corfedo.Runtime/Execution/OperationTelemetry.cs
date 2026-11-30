using System.Diagnostics;
using System.Diagnostics.Metrics;
using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Execution;

/// <summary>Receives the descriptor around each operation's execution in its scope. Tests use it to capture executed operations.</summary>
public interface IInvocationObserver
{
    IDisposable? Begin(OperationDescriptor descriptor);
}

/// <summary>
/// One activity and one <c>corfedo.operation.duration</c> measurement per invocation. Every tag value comes from the catalogue or a
/// fixed set; payloads, actors and tenants are never tags.
/// </summary>
internal readonly struct OperationTelemetry
{
    public const string Name = "Corfedo.Operations";
    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("corfedo.operation.duration", "s",
        "Duration of operation invocations, including admission.");

    private readonly OperationDescriptor _descriptor;
    private readonly string _channel;
    private readonly string _transport;
    private readonly Activity? _activity;
    private readonly long _started;

    public OperationTelemetry(OperationDescriptor descriptor, string channel, bool remote)
    {
        _descriptor = descriptor;
        _channel = channel;
        _transport = remote ? "remote" : "local";
        _started = Stopwatch.GetTimestamp();
        _activity = Source.StartActivity(descriptor.Id);
        if (_activity is { IsAllDataRequested: true })
            _activity.SetTag("operation", descriptor.Id).SetTag("kind", descriptor.KindTag).SetTag("channel", channel).SetTag("transport", _transport);
    }

    public static string Channel(InvocationAuthority? authority) => ChannelSets.Of(authority) switch
    {
        ChannelSet.Browser => "browser", ChannelSet.Api => "api", ChannelSet.Mcp => "mcp", ChannelSet.Ai => "ai",
        ChannelSet.Issuer => "issuer", ChannelSet.Integration => "integration", _ => "unspecified"
    };

    public static string Outcome(Exception error) => error switch
    {
        OperationFailure failure => failure.Code.PublicName(),
        OperationCanceledException => "cancelled",
        _ => FailureCode.Internal.PublicName()
    };

    public void Complete(string outcome)
    {
        Duration.Record(Stopwatch.GetElapsedTime(_started).TotalSeconds,
            new("operation", _descriptor.Id), new("kind", _descriptor.KindTag), new("channel", _channel),
            new("transport", _transport), new("outcome", outcome));
        if (_activity is null) return;
        _activity.SetTag("outcome", outcome);
        if (outcome != "ok") _activity.SetStatus(ActivityStatusCode.Error, outcome);
        _activity.Dispose();
    }
}
