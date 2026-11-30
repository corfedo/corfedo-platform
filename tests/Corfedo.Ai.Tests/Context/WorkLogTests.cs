using Corfedo.Ai.Context;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Context;

/// <summary>The work log digest of a transcript and its bound.</summary>
[Trait("Category", "Unit")]
public sealed class WorkLogTests
{
    [Fact]
    public void Calls_are_digested_with_their_arguments_items_and_flags_without_content()
    {
        var (search, read, failed, subagent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        AgentTranscriptEntry[] transcript =
        [
            new TranscriptUserInput { StepNumber = 0, Text = "Where?" },
            new TranscriptAssistantText { StepNumber = 1, Text = "Looking\nfirst." },
            Call(1, search, "search_code", """{"query":"needle"}"""),
            Call(1, read, "read_file", """{"repository":"acme/a","path":"src/b.cs"}"""),
            Call(1, failed, "list_tree", """{"repository":"acme/z"}"""),
            Call(1, subagent, "delegate", """{"task":"Check."}"""),
            Result(1, search, """{"results":[{"cite":"c1","repository":"forge.example/acme/a","path":"src/a.cs","excerpts":[{"start_line":3,"end_line":5,"text":"secret"},{"start_line":9,"end_line":9,"text":"x"}]},{"cite":"c2","repository":"forge.example/acme/a","name":"Index"}],"status":"complete","output_truncated":true,"continuation":"next"}"""),
            Result(1, read, """{"cite":"c3","repository":"forge.example/acme/a","path":"src/b.cs","start_line":1,"end_line":40,"line_count":40,"truncated":false,"content":"secret"}"""),
            Result(1, failed, """{"code":"not_found","message":"Nothing exists.","retryable":false}""", error: true),
            Result(1, subagent, """{"answer":"It is in src/a.cs.","outcome":"completed"}"""),
        ];
        Assert.Equal("""
            [step 1] wrote: Looking first.
            [step 1] search_code {"query":"needle"} → 2 results: c1 forge.example/acme/a src/a.cs:3-9; c2 forge.example/acme/a, truncated, more available
            [step 1] read_file {"repository":"acme/a","path":"src/b.cs"} → 1 result: c3 forge.example/acme/a src/b.cs:1-40
            [step 1] list_tree {"repository":"acme/z"} → error not_found
            [step 1] delegate {"task":"Check."} → answer (completed): It is in src/a.cs.

            """.Replace("\r\n", "\n"), WorkLog.Render(transcript, 10_000));
    }

    [Fact]
    public void Text_results_are_digested_by_their_cited_items()
    {
        var (search, read, list) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        AgentTranscriptEntry[] transcript =
        [
            Call(1, search, "search_code", """{"query":"needle"}"""),
            Call(1, read, "read_file", """{"path":"src/b.cs"}"""),
            Call(1, list, "list_repositories", "{}"),
            Result(1, search, "status: complete\n## forge.example/acme/a revision abc\n[c1] src/a.cs\n3\tsecret\n## forge.example/acme/b\n[c2] repository\ncontinuation: next\n"),
            Result(1, read, "## forge.example/acme/a revision abc\n[c3] src/b.cs (40 lines)\n1\tsecret\n"),
            Result(1, list, "120 repositories, 1-2 on this page\nforge.example/acme/a HEAD revision abc\nforge.example/acme/b not indexed, no code access\ncontinuation: next\n"),
        ];
        Assert.Equal("""
            [step 1] search_code {"query":"needle"} → 2 results: c1 forge.example/acme/a src/a.cs; c2 forge.example/acme/b repository, more available
            [step 1] read_file {"path":"src/b.cs"} → 1 result: c3 forge.example/acme/a src/b.cs (40 lines)
            [step 1] list_repositories {} → 2 results: forge.example/acme/a; forge.example/acme/b, more available

            """.Replace("\r\n", "\n"), WorkLog.Render(transcript, 10_000));
    }

    // The newest entries are kept within the bound; the older ones collapse into one counted line, the same way each time.
    [Fact]
    public void Beyond_the_bound_the_oldest_entries_collapse_into_one_counted_line()
    {
        var transcript = Enumerable.Range(1, 30).Select(step => (AgentTranscriptEntry)new TranscriptAssistantText { StepNumber = step, Text = $"Note {step}." })
            .ToArray();
        var log = WorkLog.Render(transcript, 200);
        var lines = log.TrimEnd('\n').Split('\n');
        Assert.Matches(@"^\[\d+ earlier entries omitted\]$", lines[0]);
        Assert.Equal("[step 30] wrote: Note 30.", lines[^1]);
        Assert.Equal(30, int.Parse(lines[0][1..lines[0].IndexOf(' ')], System.Globalization.CultureInfo.InvariantCulture) + lines.Length - 1);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(log) <= 200);
        Assert.Equal(log, WorkLog.Render(transcript, 200));
        Assert.Equal(30, WorkLog.Render(transcript, 10_000).TrimEnd('\n').Split('\n').Length);
    }

    private static TranscriptToolCall Call(int step, Guid id, string name, string arguments) =>
        new() { StepNumber = step, ToolInvocationId = id, ToolName = name, Arguments = arguments };

    private static TranscriptToolResult Result(int step, Guid id, string content, bool error = false) =>
        new() { StepNumber = step, ToolInvocationId = id, Content = content, IsError = error };
}
