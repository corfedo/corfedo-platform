using Corfedo.Engine.Protocol.V1;
using Grpc.Core;

namespace Corfedo.Testing.Hosting.Fleet;

/// <summary>Fleet calls as a search node makes them: readiness as one client stream of parts, assignment sets assembled from their parts.</summary>
public static class EngineFleetCalls
{
    /// <summary>Encoded bytes of one readiness part, at most, as the engine cuts them.</summary>
    public const int PartBytes = 1024 * 1024;

    /// <summary>Sends a readiness report as one stream, each entry whole in one part.</summary>
    public static async Task<ReportReadinessResponse> ReportReadinessAsync(this EngineFleet.EngineFleetClient client, ReportReadinessRequest report,
        Metadata headers, CancellationToken cancellationToken = default)
    {
        using var call = client.ReportReadiness(headers, cancellationToken: cancellationToken);
        foreach (var part in Parts(report)) await call.RequestStream.WriteAsync(part, cancellationToken);
        await call.RequestStream.CompleteAsync();
        return await call.ResponseAsync;
    }

    /// <summary>A report's parts of at most <see cref="PartBytes"/>, the refusal in the first.</summary>
    public static List<ReadinessPart> Parts(ReportReadinessRequest report)
    {
        var parts = new List<ReadinessPart> { new() { Node = report.Node, SnapshotRevision = report.SnapshotRevision, Refusal = report.Refusal } };
        var size = parts[0].CalculateSize();
        ReadinessPart Room(Google.Protobuf.IMessage entry)
        {
            var bytes = entry.CalculateSize() + 6;
            var last = parts[^1];
            if (size + bytes > PartBytes && last.Artifacts.Count > 0)
            {
                parts.Add(last = new() { Node = report.Node, SnapshotRevision = report.SnapshotRevision });
                size = last.CalculateSize();
            }
            size += bytes;
            return last;
        }
        foreach (var entry in report.Artifacts) Room(entry).Artifacts.Add(entry);
        return parts;
    }

    /// <summary>The next assignment set of a watch, assembled from its parts; null when the stream ends first.</summary>
    public static async Task<AssignmentSnapshot?> ReadSetAsync(this IAsyncStreamReader<AssignmentPart> stream, CancellationToken cancellationToken = default)
    {
        AssignmentSnapshot? set = null;
        while (await stream.MoveNext(cancellationToken))
        {
            var part = stream.Current;
            if (part.Part == 0) set = new() { Node = part.Node, SnapshotRevision = part.SnapshotRevision };
            if (set is null || part.SnapshotRevision != set.SnapshotRevision) throw new InvalidOperationException("Assignment parts out of order.");
            set.Search.Add(part.Search);
            if (part.Part + 1 == part.PartCount) return set;
        }
        return null;
    }
}
