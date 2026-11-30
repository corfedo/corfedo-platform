using Corfedo.Ai.Prompts;
using Corfedo.Ai.Scripting.Calls;
using Corfedo.Contracts.Ai;
using Corfedo.Tools;
using Corfedo.Tools.Records;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Scripting.Tool;

/// <summary>
/// The run_script tool as the model sees it: what a script may do, the TypeScript declarations of the records of the run's catalog tools and
/// of the file operations the run offers, and, with search_code, one example. The description is part of the cached prompt prefix of a run.
/// </summary>
public static class RunScriptTool
{
    public const string Name = "run_script";

    private const string Description = """
        Runs JavaScript that calls tools and computes over their results, for questions that need many calls or counting: only what the script returns enters the conversation.
        code is the body of an async function. Return a string, or a value that is returned as JSON; at most 32 KiB.
        await tools.call(name, args) takes a tool's name and arguments as for a direct call and resolves to its record, declared below as Results[name]; a failed call rejects with an Error that has code, message and retryable. Reading a field a record does not declare throws.
        Every item has a ref. Return an item's ref with what you report about it: refs in the result become citation keys, which you cite as for direct results. Items you do not return are not evidence.
        ss is simple-statistics (ss.mean, ss.median, ss.quantile, ss.standardDeviation, ss.sampleCorrelation, …). console.log output is returned after the result.
        Write plain JavaScript: no TypeScript annotations, imports, timers or network. A script makes at most 1,000 calls, 8 at a time, and runs at most 25 seconds. delegate, run_script and the caller's tools are called directly, not from a script.
        """;

    private const string Example = """
        Example:
        const queries = ['"new NpgsqlConnection("', '"NpgsqlDataSource.Create("'];
        const pages = await Promise.all(queries.map(query => tools.call('search_code', { query })));
        const files = {};
        pages.forEach((page, i) => page.hits.forEach(hit => (files[hit.repository] ??= []).push({ query: queries[i], path: hit.path, ref: hit.ref })));
        const counts = Object.values(files).map(x => x.length);
        return { repositories: counts.length, median: counts.length ? ss.median(counts) : 0, files };
        """;

    private const string FilesRead = """
        files.list(args) and files.read(args) take the arguments of files_list and files_read and resolve to Files[name].
        """;

    private const string FilesWrite = """
        files.list, files.read, files.write and files.edit take the arguments of files_list, files_read, files_write and files_edit and resolve to Files[name]; a failed operation rejects as a failed call does, with currentVersion for stale_version. Refs in written text become citation keys: write `[${hit.path}](cite:${hit.ref})`.
        """;

    /// <summary>
    /// The declaration for a run whose catalog tools are <paramref name="tools"/>, in catalog order, and whose scripts reach the conversation's
    /// files as <paramref name="files"/> allows.
    /// </summary>
    public static AIFunctionDeclaration Declare(IReadOnlyCollection<string> tools, AgentScriptFiles files = AgentScriptFiles.None)
    {
        var offered = ToolCatalog.Tools.Where(x => tools.Contains(x.Name)).ToArray();
        var text = Description + "\n"
            + (files switch { AgentScriptFiles.Write => FilesWrite + "\n", AgentScriptFiles.Read => FilesRead + "\n", _ => "" })
            + RecordDeclarations.TypeScript(offered) + (ScriptFiles.Declarations(files) is { } declared ? declared : "")
            + (tools.Contains(ToolCatalog.SearchCode) ? Example : "");
        return ToolArguments.Declare<RunScriptArguments>(Name, text.ReplaceLineEndings("\n").TrimEnd());
    }
}
