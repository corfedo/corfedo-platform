using System.Security.Cryptography;
using Corfedo.Contracts.Ai;
using MessagePack;

namespace Corfedo.Ai.Runs;

/// <summary>
/// The SHA-256 of a start request's content as sent, without its client message ID and conversation: text, the profile as requested (an
/// omitted profile is its own value), sources, context references, limits, tools, client tools and output schema. A repeat with an omitted
/// profile therefore matches its message even after the tenant's default profile changed.
/// </summary>
internal static class RequestFingerprint
{
    public static byte[] Of(StartAgentRunRequest request) => SHA256.HashData(
        MessagePackSerializer.Serialize(request with { ClientMessageId = Guid.Empty, ConversationId = null }, MessagePackSerializerOptions.Standard));
}
