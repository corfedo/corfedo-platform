using System.Buffers;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;

namespace Corfedo.Features.Search.Engine;

/// <summary>Engine build pins as <see cref="BuildPins"/>: repository IDs, the 16-byte build IDs in one field and attempts, as three lists
/// of equal length.</summary>
public static class EngineBuildPins
{
    public static BuildPins Create(IEnumerable<(ulong Repository, BuildAttemptIdentity Build)> pins)
    {
        var result = new BuildPins();
        var ids = new ArrayBufferWriter<byte>();
        foreach (var (repository, build) in pins)
        {
            if (build.BuildId.Length != 16) throw new ArgumentException("Engine build IDs are 16 bytes.", nameof(pins));
            result.RepositoryIds.Add(repository);
            ids.Write(build.BuildId.Span);
            result.Attempts.Add(build.Attempt);
        }
        // The buffer is not written again, so the field wraps it instead of copying it.
        result.BuildIds = UnsafeByteOperations.UnsafeWrap(ids.WrittenMemory);
        return result;
    }
}
