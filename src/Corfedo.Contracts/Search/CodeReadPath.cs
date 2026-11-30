using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Corfedo.Contracts.Search;

public static class CodeReadPath
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // The engine's repository path rule (FileReference in the engine's content.proto): UTF-8 text of at most 4096 bytes,
    // "/"-separated components other than empty, "." and "..", and no control characters. Every other character, ":" and "\"
    // included, belongs to the name; paths are compared as given, never normalized. Only the request's directory allows the empty root.
    public static bool Valid([NotNullWhen(true)] string? path, bool allowRoot = false)
    {
        if (path is null || path.Length > 4096) return false;
        if (path.Length == 0) return allowRoot;
        if (path.Any(char.IsControl) || path.Split('/').Any(x => x is "" or "." or "..")) return false;
        try
        {
            return Utf8.GetByteCount(path) <= 4096;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }
}
