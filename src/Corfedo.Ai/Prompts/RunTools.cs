using System.Text.Json;
using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Schemas;
using Corfedo.Ai.Scripting.Tool;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Corfedo.Tools;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Prompts;

/// <summary>A run's frozen tool list, core tools then client tools, and its storage.</summary>
internal static class RunTools
{
    // Reads the scope qualifiers of search_code and find_usages need when delegated: depends_on: reads dependencies, affected_by: reads
    // security findings.
    private static readonly RepositoryPermissions[] ScopeReads = [RepositoryPermissions.DependenciesRead, RepositoryPermissions.SecurityRead];

    /// <summary>
    /// The profile's tools, narrowed by the run request, in the fixed core order, with list_repositories whenever another catalog tool is
    /// offered. A catalog tool needs the repository permissions the catalog states for it delegated; run_script needs a catalog tool other than
    /// list_repositories, whose records its description declares; delegate needs a subagent depth and fan-out above 0. The files switch offers
    /// every file tool; without it, files_list and files_read are offered when the conversation has files.
    /// </summary>
    public static IReadOnlyList<ComposedTool> Select(IReadOnlyList<string> profileTools, IReadOnlyList<string>? requested,
        Func<RepositoryPermissions, bool> delegates, bool delegation, bool hasFiles)
    {
        if (requested?.FirstOrDefault(name => !profileTools.Contains(name)) is { } other)
            throw new OperationFailure(FailureCode.InvalidArgument, $"The profile does not offer the tool {other}.");
        var offered = CoreTools.ProfileTools
            .Where(name => profileTools.Contains(name) && (requested is null || requested.Contains(name))
                && (ToolCatalog.Contains(name) ? delegates(ToolCatalog.Get(name).Permissions)
                    : name is CoreTools.RunScript or FileTools.ProfileSwitch || delegation))
            .ToHashSet(StringComparer.Ordinal);
        if (!offered.Any(ToolCatalog.Contains)) offered.Remove(CoreTools.RunScript);
        else offered.Add(CoreTools.ListRepositories);
        if (offered.Remove(FileTools.ProfileSwitch)) offered.UnionWith(FileTools.Names);
        else if (hasFiles) offered.UnionWith(FileTools.ReadTools);
        var catalog = offered.Where(ToolCatalog.Contains).ToArray();
        var files = FileTools.ScriptAccess(offered);
        return CoreTools.Names.Where(offered.Contains).Select(name => ComposedTool.Of(AiToolKind.Core,
            name == CoreTools.RunScript ? RunScriptTool.Declare(catalog, files) : CoreTools.Declarations[name])).ToArray();
    }

    /// <summary>
    /// The tools of a fresh subagent's composition: the run's tools without return_artifact, since the agent that delegated the task returns
    /// files, and at the maximum depth without delegate.
    /// </summary>
    public static IReadOnlyList<ComposedTool> Subagent(IReadOnlyList<ComposedTool> tools, AgentComposition composition) =>
        [.. tools.Where(x => x.Kind == AiToolKind.Client || (x.Declaration.Name != FileTools.ReturnArtifact
            && (composition != AgentComposition.LastLevelSubagent || x.Declaration.Name != CoreTools.Delegate)))];

    /// <summary>
    /// The repository permissions a run with these tools holds: those its catalog tools need, and with search_code or find_usages also the
    /// delegated reads of their scope qualifiers.
    /// </summary>
    public static RepositoryPermissions Permissions(IReadOnlyList<ComposedTool> tools, Func<RepositoryPermissions, bool> delegates)
    {
        var names = tools.Where(x => x.Kind == AiToolKind.Core).Select(x => x.Declaration.Name).Where(ToolCatalog.Contains).ToArray();
        var permissions = names.Aggregate(RepositoryPermissions.None, (all, name) => all | ToolCatalog.Get(name).Permissions);
        return names.Contains(CoreTools.SearchCode) || names.Contains(ToolCatalog.FindUsages) ? ScopeReads.Where(delegates).Aggregate(permissions, (all, read) => all | read) : permissions;
    }

    /// <summary>
    /// The caller's tools in declaration order. A name may not be a core tool's, and parameters are a JSON Schema 2020-12 object schema
    /// whose references resolve within it.
    /// </summary>
    public static IEnumerable<ComposedTool> Client(IReadOnlyList<AiClientTool> tools) => tools.Select(tool =>
    {
        if (CoreTools.IsCore(tool.Name)) throw new OperationFailure(FailureCode.InvalidArgument, $"The client tool {tool.Name} has the name of a core tool.");
        var subject = $"The parameter schema of {tool.Name}";
        using (RunSchema.Compile(tool.ParametersSchema, subject)) { }
        using var schema = JsonDocument.Parse(tool.ParametersSchema);
        if (schema.RootElement.ValueKind != JsonValueKind.Object || !schema.RootElement.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
            || type.GetString() != "object")
            throw new OperationFailure(FailureCode.InvalidArgument, $"{subject} describes an object (\"type\": \"object\").");
        return ComposedTool.Of(AiToolKind.Client, AIFunctionFactory.CreateDeclaration(tool.Name, tool.Description, schema.RootElement.Clone()));
    });

    /// <summary>
    /// Stores the ordered list of one of the run's compositions; definitions are shared by every run of the tenant, and concurrent starts may
    /// insert the same one.
    /// </summary>
    public static async Task StoreAsync(CorfedoDbContext db, Guid tenant, Guid run, AgentComposition composition, IReadOnlyList<ComposedTool> tools,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        for (var ordinal = 0; ordinal < tools.Count; ordinal++)
        {
            var tool = tools[ordinal];
            await RunDefinitions.StoreAsync(db, $"""
                INSERT INTO ai.tool_definitions ("TenantId", "Hash", "Kind", "Name", "Description", "ParametersSchema", "CreatedAt")
                VALUES ({tenant}, {tool.Hash}, {(int)tool.Kind}, {tool.Declaration.Name}, {tool.Declaration.Description}, {tool.Schema}, {now})
                ON CONFLICT DO NOTHING
                """, $"""SELECT 1 AS "Value" FROM ai.tool_definitions WHERE "TenantId" = {tenant} AND "Hash" = {tool.Hash} FOR KEY SHARE""", cancellationToken);
            db.AgentRunTools.Add(new() { TenantId = tenant, RunId = run, Composition = composition, Ordinal = ordinal, ToolDefinitionHash = tool.Hash });
        }
    }
}
