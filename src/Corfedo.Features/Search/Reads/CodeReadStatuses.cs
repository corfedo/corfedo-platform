using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;

namespace Corfedo.Features.Search.Reads;

internal static class CodeReadStatuses
{
    // Addressed reads resolve staleness before the engine call; an engine-side stale pin, scope or reference failure for a
    // resolved build means the build is not readable on that node.
    public static CodeReadStatus Map(ReadStatus status) => status switch
    {
        ReadStatus.Found => CodeReadStatus.Found,
        ReadStatus.NotFound => CodeReadStatus.NotFound,
        _ => CodeReadStatus.Unavailable
    };
}
