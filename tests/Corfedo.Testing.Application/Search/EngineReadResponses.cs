using System.Text;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;

namespace Corfedo.Testing.Application.Search;

public static class EngineReadResponses
{
    public static ReadFileResponse Found(ReadFileRequest request) => Found(request, "0123456789ab");

    // Reads like the engine: a byte range bounded by MaxBytes, or a one-based line range (absent: from line 1) that a byte bound
    // ends after the last complete line that fits, or inside a first line longer than the bound.
    public static ReadFileResponse Found(ReadFileRequest request, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var size = (ulong)bytes.Length;
        var lineCount = bytes.Length == 0 ? 0u : Line(bytes, size - 1);
        ulong start, requestedEnd, end;
        var partial = false;
        if (request.RangeCase == ReadFileRequest.RangeOneofCase.Bytes)
        {
            start = request.Bytes.Start; requestedEnd = request.Bytes.End;
            if (requestedEnd > size || start > requestedEnd) return new() { File = request.File.Clone(), Status = ReadStatus.InvalidReference };
            end = Math.Min(requestedEnd, start + request.MaxBytes);
            partial = end > start && end < size && bytes[end - 1] != (byte)'\n';
        }
        else
        {
            var first = request.RangeCase == ReadFileRequest.RangeOneofCase.Lines ? request.Lines.Start : 1;
            if (first > lineCount + 1) return new() { File = request.File.Clone(), Status = ReadStatus.InvalidReference };
            var last = request.RangeCase == ReadFileRequest.RangeOneofCase.Lines && request.Lines.HasEnd ? Math.Min(request.Lines.End, lineCount) : lineCount;
            start = LineStart(bytes, first);
            requestedEnd = last < first ? start : LineStart(bytes, last + 1);
            end = requestedEnd;
            if (end - start > request.MaxBytes)
            {
                var window = bytes.AsSpan((int)start, (int)request.MaxBytes);
                var lineBreak = window.LastIndexOf((byte)'\n');
                end = lineBreak >= 0 ? start + (ulong)lineBreak + 1 : start + request.MaxBytes;
                partial = lineBreak < 0;
            }
        }
        // A line read starts on the requested line, also when it is empty at the file end.
        var startLine = request.RangeCase == ReadFileRequest.RangeOneofCase.Lines ? request.Lines.Start : Line(bytes, start);
        return new() { File = request.File.Clone(), Status = ReadStatus.Found, Path = request.File.Path, Language = "csharp",
            Content = ByteString.CopyFrom(bytes.AsSpan((int)start, (int)(end - start))), FileSizeBytes = size,
            ReturnedRange = new() { Start = start, End = end }, Truncated = end < requestedEnd,
            StartLine = startLine, EndLine = end > start ? Line(bytes, end - 1) : startLine - 1, LineCount = lineCount, LastLinePartial = partial };
    }

    // A line starts at 0 and after every line break; the line of a byte is the number of line starts at or before it.
    private static uint Line(byte[] bytes, ulong position) => 1 + (uint)bytes.AsSpan(0, (int)Math.Min(position, (ulong)bytes.Length)).Count((byte)'\n');
    private static ulong LineStart(byte[] bytes, uint line)
    {
        var offset = 0;
        for (var current = 1u; current < line; current++)
        {
            var next = bytes.AsSpan(offset).IndexOf((byte)'\n');
            if (next < 0) return (ulong)bytes.Length;
            offset += next + 1;
        }
        return (ulong)offset;
    }
}
