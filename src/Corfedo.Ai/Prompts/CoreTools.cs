using Corfedo.Ai.Files.Tools;
using Corfedo.Tools;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Prompts;

/// <summary>
/// The core agent tools, in the fixed order of every run's tool list, with the declarations sent to the model: the read tools of the shared
/// catalog, run_script, the file tools, then delegate. run_script's declaration depends on the run's catalog tools.
/// </summary>
public static class CoreTools
{
    public const string ListRepositories = ToolCatalog.ListRepositories, SearchCode = ToolCatalog.SearchCode, ReadFile = ToolCatalog.ReadFile,
        ListTree = ToolCatalog.ListTree, RunScript = Scripting.Tool.RunScriptTool.Name, Delegate = "delegate";

    public static IReadOnlyList<string> Names { get; } = [.. ToolCatalog.Names, RunScript, .. FileTools.Names, Delegate];

    /// <summary>
    /// The tools a profile chooses from; list_repositories is offered with every other catalog tool instead, and files is the switch that
    /// offers the file tools.
    /// </summary>
    public static IReadOnlyList<string> ProfileTools { get; } = [.. ToolCatalog.Names.Where(x => x != ListRepositories), RunScript, FileTools.ProfileSwitch, Delegate];

    /// <summary>The tools of the shared catalog, which read repositories with the permissions the catalog states for each.</summary>
    public static IReadOnlyList<string> CatalogTools => ToolCatalog.Names;

    public static bool IsCore(string name) => Names.Contains(name);

    /// <summary>Declarations only: the agent loop executes every call itself. run_script's is <see cref="Scripting.Tool.RunScriptTool.Declare"/>.</summary>
    internal static IReadOnlyDictionary<string, AIFunctionDeclaration> Declarations { get; } = ToolCatalog.Tools
        .Select(x => AIFunctionFactory.CreateDeclaration(x.Name, x.Description, x.Schema))
        .Concat(FileTools.Declarations)
        .Append(ToolArguments.Declare<DelegateArguments>(Delegate,
            "Starts a subagent with a self-contained task and returns its answer. Mode fresh starts from the task only; fork also gives it this conversation so far."))
        .ToDictionary(x => x.Name, StringComparer.Ordinal);
}
