using System.Text;
using Corfedo.Contracts.Search;
using Corfedo.Tools.Records;

namespace Corfedo.Tools.Tests.Records;

/// <summary>Script records of reads, the records every catalog tool declares, and the TypeScript declarations generated from them.</summary>
[Trait("Category", "Unit")]
public sealed class RecordTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    // A read's record carries the lines read, where a cut read continues and its content; the text and record come from one response.
    [Fact]
    public async Task A_read_records_its_lines_and_where_it_continues()
    {
        var gateway = new FakeGateway().On<ReadCodeFileRequest, ReadCodeFileResponse>(_ => new()
        {
            Status = CodeReadStatus.Found, Repository = "example.test/acme/api", Path = "src/a.cs", Revision = Commit, Language = "csharp", RepositoryId = 7,
            Content = Encoding.UTF8.GetBytes("one\ntwo\n"), Lines = new() { Start = 3, End = 4 }, LineCount = 9, FileSizeBytes = 100, Truncated = true
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("read_file", """{"repository":"api","path":"src/a.cs","start_line":3,"end_line":4}"""));
        Assert.Equal("""
            {
              "ref": "r0",
              "repository": "example.test/acme/api",
              "revision": "0123456789ab",
              "path": "src/a.cs",
              "language": "csharp",
              "startLine": 3,
              "endLine": 4,
              "lineCount": 9,
              "truncated": true,
              "nextLine": 5,
              "content": "one\ntwo\n"
            }
            """, ScriptJson.Of(output));
    }

    // A directory page records entries by their path from the root, sizes for files only, and why the engine cut the page short.
    [Fact]
    public async Task A_tree_records_its_entries_and_partial_status()
    {
        var gateway = new FakeGateway().On<ListCodeTreeRequest, ListCodeTreeResponse>(_ => new()
        {
            Status = CodeReadStatus.Found, Repository = "example.test/acme/api", Revision = Commit, RepositoryId = 7, Continuation = "more",
            Entries = [new() { Path = "src/parse", Directory = true }, new() { Path = "src/a.cs", Directory = false, SizeBytes = 2048 }],
            Execution = new() { WorkUnits = 1, ArtifactsExamined = 1, RetainedResults = 1, PartialReasons = [SearchPartialReason.Deadline] }
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("list_tree", """{"repository":"api","directory":"src/"}"""));
        Assert.Equal("""
            {
              "ref": "r0",
              "repository": "example.test/acme/api",
              "revision": "0123456789ab",
              "path": "src",
              "status": "partial",
              "causes": [
                "deadline"
              ],
              "entries": [
                {
                  "path": "src/parse",
                  "directory": true
                },
                {
                  "path": "src/a.cs",
                  "directory": false,
                  "size": 2048
                }
              ],
              "continuation": "more"
            }
            """, ScriptJson.Of(output));
    }

    // Every record field has a script type, and the declarations of the full catalog match the snapshot: a record that changes fails here
    // until the snapshot is reviewed and updated with it.
    [Fact]
    public void The_declarations_of_the_catalog_match_the_snapshot()
    {
        var declarations = RecordDeclarations.TypeScript(ToolCatalog.Tools);
        var snapshot = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Records", "RecordDeclarations.snapshot.ts")).ReplaceLineEndings("\n");
        Assert.True(snapshot == declarations, "The record declarations changed; review them and update RecordDeclarations.snapshot.ts:\n" + declarations);
    }
}
