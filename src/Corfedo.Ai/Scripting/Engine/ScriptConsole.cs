using System.Text;

namespace Corfedo.Ai.Scripting.Engine;

/// <summary>
/// A script's console output, one line per call, warnings and errors marked; output beyond the limit is dropped and counted. Written only on
/// the engine's thread.
/// </summary>
internal sealed class ScriptConsole(int limit)
{
    private readonly StringBuilder _text = new();
    private int _bytes, _dropped;

    public void Write(string level, string line)
    {
        var text = level switch { "warn" => "warning: " + line, "error" => "error: " + line, _ => line } + "\n";
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (_dropped > 0 || _bytes + bytes > limit) { _dropped++; return; }
        _text.Append(text);
        _bytes += bytes;
    }

    /// <summary>The kept lines, then how many were dropped, if any.</summary>
    public string Text => _dropped == 0 ? _text.ToString()
        : _text + $"[{_dropped} more console lines were dropped after {limit >> 10} KiB; log less]\n";

    public bool Empty => _bytes == 0 && _dropped == 0;
}
