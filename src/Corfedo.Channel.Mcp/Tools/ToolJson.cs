using System.Text.Json;
using Corfedo.Tools.Arguments;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Corfedo.Channel.Mcp;

/// <summary>
/// Where MCP tools meet the SDK's JSON: a tool's input schema is the one <see cref="ToolArguments"/> generates, and a call's arguments are
/// handed unread to its binder, which rejects unknown members, missing required members, wrong types and values outside the annotations.
/// </summary>
internal static class ToolJson
{
    public static Tool Protocol(string name, string description, JsonElement schema, ToolAnnotations annotations) =>
        new() { Name = name, Description = description, InputSchema = schema, Annotations = annotations };

    public static Tool Protocol<TArguments>(string name, string description, ToolAnnotations annotations) where TArguments : class =>
        Protocol(name, description, ToolArguments.SchemaOf<TArguments>(), annotations);

    /// <summary>The call's arguments as the JSON object the binder reads.</summary>
    public static string Arguments(RequestContext<CallToolRequestParams> request) =>
        JsonSerializer.Serialize(request.Params?.Arguments ?? new Dictionary<string, JsonElement>(), McpJson.Options);

    public static T Read<T>(RequestContext<CallToolRequestParams> request) where T : class => ToolArguments.Read<T>(Arguments(request));
}
