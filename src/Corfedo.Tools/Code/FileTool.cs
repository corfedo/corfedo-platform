using System.Buffers;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Records;
using Corfedo.Tools.Text;

namespace Corfedo.Tools.Code;

/// <summary>read_file over the file read operation, at most 64 KiB per read.</summary>
internal static class FileTool
{
    public const int MaximumBytes = 64 * 1024;

    public static async Task<ToolResult> ReadAsync(IGateway gateway, ReadFileArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        if (arguments.EndLine < arguments.StartLine)
            throw new OperationFailure(FailureCode.InvalidArgument, "end_line must not be before start_line.");

        var response = await gateway.InvokeAsync(new ReadCodeFileRequest
        {
            File = new()
            {
                Repository = arguments.Repository,
                Path = arguments.Path,
                Revision = arguments.Revision
            },
            Lines = arguments.StartLine is null && arguments.EndLine is null
                ? null
                : new() { Start = (uint)(arguments.StartLine ?? 1), End = (uint?)arguments.EndLine },
            MaximumBytes = MaximumBytes
        }, authority, cancellationToken);

        if (Unread(response.Status, response.CurrentRevision) is { } unread)
            return unread;

        // A file above the build's file limit has no stored content; the answer names it with its size.
        if (response.ContentOmitted)
            return new ToolOutput
            {
                ResultCount = 1,
                Items =
                [
                    new()
                    {
                        Kind = ToolItemKind.Source,
                        RepositoryId = response.RepositoryId,
                        Repository = response.Repository,
                        Revision = response.Revision,
                        Path = response.Path,
                        LineCount = 0
                    }
                ],
                Render = keys => ToolText.Read(new()
                {
                    Cite = keys?[0],
                    Repository = response.Repository,
                    Revision = Revisions.Short(response.Revision),
                    Path = response.Path,
                    Language = response.Language,
                    LineCount = 0,
                    OmittedBytes = (long)response.FileSizeBytes
                }),
                Record = refs => new ReadFileResult
                {
                    Ref = refs[0],
                    Repository = response.Repository,
                    Revision = Revisions.Short(response.Revision),
                    Path = response.Path,
                    Language = response.Language,
                    LineCount = 0,
                    Truncated = false,
                    OmittedBytes = (long)response.FileSizeBytes
                }
            };

        var content = Decode(response);
        var (start, end) = Revisions.Lines(content.Lines);

        return new ToolOutput
        {
            ResultCount = 1,
            Items =
            [
                new()
                {
                    Kind = ToolItemKind.Source,
                    RepositoryId = response.RepositoryId,
                    Repository = response.Repository,
                    Revision = response.Revision,
                    Path = response.Path,
                    LineCount = (int)response.LineCount,
                    Lines = Revisions.Range(start, end)
                }
            ],
            Render = keys => ToolText.Read(new()
            {
                Cite = keys?[0],
                Repository = response.Repository,
                Revision = Revisions.Short(response.Revision),
                Path = response.Path,
                Language = response.Language,
                Start = start,
                End = end,
                LineCount = (int)response.LineCount,
                Truncated = content.Truncated,
                NextLine = content.NextLine,
                Content = content.Text
            }),
            Record = refs => new ReadFileResult
            {
                Ref = refs[0],
                Repository = response.Repository,
                Revision = Revisions.Short(response.Revision),
                Path = response.Path,
                Language = response.Language,
                StartLine = start,
                EndLine = end,
                LineCount = (int)response.LineCount,
                Truncated = content.Truncated,
                NextLine = content.NextLine,
                Content = content.Text
            }
        };
    }

    // A read that found nothing to return.
    internal static ToolUnread? Unread(CodeReadStatus status, string? currentRevision) => status == CodeReadStatus.Found
        ? null
        : new() { Status = status, CurrentRevision = status == CodeReadStatus.Stale ? Revisions.Short(currentRevision) : null };

    /// <summary>
    /// The text of a read: null when the bytes are not strict UTF-8 without NUL. A read cut inside a character keeps the complete characters
    /// before it, so the lines it returns end where the kept bytes end. Next line is where the requested lines or the file continue after a
    /// cut read; a cut line is not continued, so the next read starts after it, also when none of its characters fit.
    /// </summary>
    internal static (string? Text, CodeLineRange? Lines, bool Truncated, int? NextLine) Decode(ReadCodeFileResponse value)
    {
        if (value.Lines is not { } lines)
            return ("", null, value.Truncated, null);

        var length = value.Content.Length;
        var readEnd = value.Bytes?.End ?? (ulong)length;
        var decoded = 0;
        var trimmed = false;
        var supported = true;
        // Decodes up to the first unsupported character, or to a character cut at the end of a read that stops inside the file.
        while (decoded < length)
        {
            var outcome = Rune.DecodeFromUtf8(value.Content.AsSpan(decoded), out var rune, out var consumed);
            if (outcome == OperationStatus.NeedMoreData && length - decoded <= 3 && readEnd < value.FileSizeBytes)
            {
                trimmed = true;
                break;
            }

            if (outcome != OperationStatus.Done || rune.Value == 0)
            {
                supported = false;
                break;
            }

            decoded += consumed;
        }

        // Trimmed bytes belong to one character on the last line, or start a new line after a kept line break.
        var lineBreak = decoded > 0 && value.Content[decoded - 1] == (byte)'\n';
        var endLine = !trimmed ? lines.End
            : decoded == 0 ? lines.Start - 1
            : lineBreak ? lines.End - 1
            : lines.End;
        var partial = trimmed ? !lineBreak : value.LastLinePartial;
        var truncated = value.Truncated || trimmed;
        var last = partial && decoded == 0 ? lines.Start : endLine;

        return (
            supported ? Encoding.UTF8.GetString(value.Content, 0, decoded) : null,
            new() { Start = lines.Start, End = endLine },
            truncated,
            truncated && last < value.LineCount ? (int)last + 1 : null);
    }
}
