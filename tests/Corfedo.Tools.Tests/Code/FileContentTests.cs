using Corfedo.Contracts.Search;
using Corfedo.Tools.Code;

namespace Corfedo.Tools.Tests.Code;

/// <summary>The text of a file read: strict UTF-8, lines that follow the returned bytes and where a cut read continues.</summary>
[Trait("Category", "Unit")]
public sealed class FileContentTests
{
    private static readonly ReadCodeFileResponse Found = new()
    {
        RepositoryId = 1, Repository = "example.test/owner/repo", Path = "src/a.cs", Revision = new string('0', 40), Status = CodeReadStatus.Found,
        Lines = new() { Start = 1, End = 1 }, LineCount = 1
    };

    [Theory]
    [InlineData("", 0UL, 0UL, "", false)]
    [InlineData("61C2A2F09F9880", 0UL, 7UL, "a¢😀", false)]
    [InlineData("EFBBBF61", 0UL, 4UL, "﻿a", false)]
    [InlineData("610062", 0UL, 3UL, null, false)]
    [InlineData("61FF62", 0UL, 3UL, null, false)]
    [InlineData("61C2", 0UL, 3UL, "a", true)]
    [InlineData("61E282", 0UL, 4UL, "a", true)]
    [InlineData("61F09F92", 0UL, 5UL, "a", true)]
    [InlineData("61C2", 0UL, 2UL, null, false)]
    [InlineData("A262", 1UL, 3UL, null, false)]
    [InlineData("C080", 0UL, 3UL, null, false)]
    [InlineData("EDA080", 0UL, 4UL, null, false)]
    public void Strict_utf8_keeps_bom_rejects_nul_and_invalid_bytes_and_trims_only_incomplete_nonfinal_tails(string hex, ulong start, ulong size, string? text, bool trimmed)
    {
        var content = Convert.FromHexString(hex);
        var decoded = FileTool.Decode(Found with { Content = content, Bytes = new() { Start = start, End = start + (ulong)content.Length }, FileSizeBytes = size });
        Assert.Equal((text, trimmed), (decoded.Text, decoded.Truncated));
    }

    // Lines follow the returned bytes: a trimmed character after a kept line break no longer opens a line, and a range trimmed to nothing
    // is empty (end = start - 1). A cut line is not continued: the next read starts after it, also when none of it fits.
    [Theory]
    [InlineData("610A62", 2u, 3u, 3u, null)]
    [InlineData("610AC3", 2u, 3u, 2u, 3)]
    [InlineData("6162C3", 2u, 2u, 2u, 3)]
    [InlineData("C3", 3u, 3u, 2u, 4)]
    [InlineData("C3", 5u, 5u, 4u, null)]
    public void File_lines_follow_the_returned_bytes(string hex, uint startLine, uint endLine, uint expectedEnd, int? nextLine)
    {
        var content = Convert.FromHexString(hex);
        var decoded = FileTool.Decode(Found with
        {
            Content = content, Bytes = new() { Start = 4, End = 4 + (ulong)content.Length }, FileSizeBytes = 20, Lines = new() { Start = startLine, End = endLine },
            LineCount = 5
        });
        Assert.Equal((startLine, expectedEnd, nextLine), (decoded.Lines!.Start, decoded.Lines.End, decoded.NextLine));
    }

    // A read the engine cut after its last complete line continues at the next line.
    [Fact]
    public void A_truncated_read_continues_after_its_last_line()
    {
        var decoded = FileTool.Decode(Found with
        {
            Content = "one\ntwo\n"u8.ToArray(), Bytes = new() { Start = 0, End = 8 }, FileSizeBytes = 14, Lines = new() { Start = 1, End = 2 }, LineCount = 3, Truncated = true
        });
        Assert.Equal(("one\ntwo\n", true, 3), (decoded.Text, decoded.Truncated, decoded.NextLine));
    }
}
