using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;

namespace Corfedo.Testing.Hosting.Search;

/// <summary>Reads a request's engine build pins back as one <see cref="BuildPin"/> per build.</summary>
public static class BuildPinsExtensions
{
    public static IReadOnlyList<BuildPin> Pins(this BuildPins pins) => pins.RepositoryIds.Select((repository, i) => new BuildPin
    {
        RepositoryId = repository,
        Build = new() { BuildId = ByteString.CopyFrom(pins.BuildIds.Span.Slice(16 * i, 16)), Attempt = pins.Attempts[i] },
    }).ToArray();
}
