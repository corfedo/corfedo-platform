using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Corfedo.Ai.Prompts;

/// <summary>
/// Writes the XML elements the runtime adds to requests: one element per line without indentation, escaped text, and output that does not
/// depend on the platform's line endings.
/// </summary>
internal static class PromptXml
{
    private static readonly XmlWriterSettings Format = new()
    {
        OmitXmlDeclaration = true, Indent = true, IndentChars = "", NewLineChars = "\n", NewLineHandling = NewLineHandling.Replace, CheckCharacters = false
    };

    public static string Write(XElement element)
    {
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, Format)) element.WriteTo(writer);
        return text.ToString();
    }
}
