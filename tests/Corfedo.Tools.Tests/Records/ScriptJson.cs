using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Tools.Records;

namespace Corfedo.Tools.Tests.Records;

internal static class ScriptJson
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = RecordDeclarations.Json.Encoder };

    /// <summary>The script record of an output as scripts receive it, with the refs r0, r1, … of its items, indented by two spaces.</summary>
    public static string Of(ToolOutput output) =>
        JsonNode.Parse(RecordDeclarations.Serialize(output.Record([.. output.Items.Select((_, i) => "r" + i)])))!.ToJsonString(Indented).ReplaceLineEndings("\n");
}
