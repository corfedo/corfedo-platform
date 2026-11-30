using System.Globalization;
using System.Text;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Corfedo.Channel.Mcp.Ai;

/// <summary>
/// A version of a file of one of the caller's MCP conversations, such as an artifact Corfedo AI returned, as an MCP resource
/// <c>corfedo://conversations/{conversationId}/files/{version}/{path}</c> with each path segment escaped. Text media types are text contents,
/// others base64 blobs.
/// </summary>
internal sealed class ConversationFileResource : McpServerResource
{
    private const string Prefix = "corfedo://conversations/";

    public override ResourceTemplate ProtocolResourceTemplate { get; } = new()
    {
        UriTemplate = Prefix + "{conversationId}/files/{version}/{+path}", Name = "conversation_file",
        Description = "A version of a file of a Corfedo AI conversation, such as a file ask_output returned."
    };

    public override IReadOnlyList<object> Metadata { get; } = [];

    public static string Uri(Guid conversation, AiRunArtifact artifact) =>
        $"{Prefix}{conversation:D}/files/{artifact.Version.ToString(CultureInfo.InvariantCulture)}/"
        + string.Join('/', artifact.Path.Split('/').Select(System.Uri.EscapeDataString));

    public override bool IsMatch(string uri) => Parse(uri) is not null;

    public override async ValueTask<ReadResourceResult> ReadAsync(RequestContext<ReadResourceRequestParams> request, CancellationToken cancellationToken = default)
    {
        var uri = request.Params?.Uri ?? throw new McpProtocolException("A resource URI is required.", McpErrorCode.InvalidParams);
        var (conversation, version, path) = Parse(uri) ?? throw new McpProtocolException("Unknown resource.", McpErrorCode.ResourceNotFound);
        var gateway = McpInvocation.Gateway(McpInvocation.Services(request));
        var content = new MemoryStream();
        string? mediaType = null;
        try
        {
            await foreach (var chunk in gateway.StreamAsync(new ReadAiConversationFileRequest { ConversationId = conversation, Path = path, Version = version },
                McpInvocation.Authority(request), cancellationToken))
            {
                mediaType ??= chunk.MediaType;
                content.Write(chunk.Data);
            }
        }
        catch (OperationFailure failure) when (failure.Code is FailureCode.NotFound or FailureCode.PermissionDenied)
        {
            throw new McpProtocolException("The file version does not exist.", McpErrorCode.ResourceNotFound);
        }
        var bytes = content.ToArray();
        return new()
        {
            Contents = [Text(mediaType) ? new TextResourceContents { Uri = uri, MimeType = mediaType, Text = Encoding.UTF8.GetString(bytes) }
                : BlobResourceContents.FromBytes(bytes, uri, mediaType)]
        };
    }

    private static bool Text(string? mediaType) => mediaType is { } type
        && (type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || (type.Split(';')[0].Trim() is var bare
                && (bare.Equals("application/json", StringComparison.OrdinalIgnoreCase) || bare.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
                    || bare.Equals("application/xml", StringComparison.OrdinalIgnoreCase) || bare.EndsWith("+xml", StringComparison.OrdinalIgnoreCase))));

    private static (Guid Conversation, int Version, string Path)? Parse(string uri)
    {
        if (!uri.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var parts = uri[Prefix.Length..].Split('/', 4);
        if (parts is not [var conversation, "files", var version, var path] || !Guid.TryParseExact(conversation, "D", out var id)
            || !int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1 || path.Length == 0)
            return null;
        var segments = path.Split('/');
        if (segments.Any(x => x.Length == 0)) return null;
        return (id, number, string.Join('/', segments.Select(System.Uri.UnescapeDataString)));
    }
}
