using System.Text;
using Corfedo.Channel.Mcp.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Tools;

namespace Corfedo.Channel.Mcp.Instructions;

/// <summary>
/// The server instructions of an MCP connection, rendered for the tools it is offered: when to use each of them and Corfedo AI, the rules
/// every catalog tool follows, and the tools the connection is not offered, so that a model can say a question needs one. A client reads
/// them once, from <c>initialize</c> or <c>server/discover</c>.
/// </summary>
internal static class ServerInstructions
{
    private const string Intro = "Corfedo searches and reads the repositories this workspace has indexed, across repositories: their code, "
        + "the packages they use and their security findings.";
    private const string Ask = "For a broad question, one that spans repositories or needs many searches and reads, such as how a mechanism "
        + "works, every place something is used or a report over many files, start with ask: Corfedo AI investigates it on the Corfedo server "
        + "and answers with citations that read_file opens. Wait for the answer with ask_output. Each question uses the workspace's AI budget "
        + "and takes longer than a tool call, so use the tools below directly for a single lookup, and read the lines an answer relies on "
        + "before you build on them.";
    private const string WithoutAsk = "Cover a broad question yourself: search, narrow to the repositories and files that hold the subject, "
        + "and read them.";
    private const string Coverage = "Tools answer only for the repositories this connection may read.";
    private const string Withheld = "Which tools a connection offers depends on the permissions chosen when it was authorized, and what they "
        + "return depends on the person's access in the workspace. When a question needs one of these tools, say that this connection does not "
        + "offer it.";
    private const string AskOff = "This workspace does not offer Corfedo AI (ask, ask_output, ask_cancel) to MCP clients.";

    /// <summary>
    /// The instructions for the connection of the request. While Corfedo AI's status cannot be read, they leave Corfedo AI out, as the tool
    /// list does.
    /// </summary>
    public static async Task<string> RenderAsync(IServiceProvider? services, CancellationToken cancellationToken)
    {
        AskAvailability? ask;
        try { ask = await AskTools.AvailabilityAsync(services, cancellationToken); }
        catch (OperationFailure failure) when (failure.Code is FailureCode.Unavailable or FailureCode.DeadlineExceeded) { ask = null; }
        return Render(CatalogTool.Delegated(services), ask);
    }

    /// <summary>The instructions for the delegated repository permissions and Corfedo AI's availability, null when it is unknown.</summary>
    public static string Render(RepositoryPermissions delegated, AskAvailability? ask)
    {
        var offered = ToolCatalog.Permitted(delegated).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var text = new StringBuilder(Intro).Append("\n\n");
        if (ask == AskAvailability.Offered) text.Append(Ask).Append("\n\n");
        foreach (var line in ToolGuidance.For(offered)) text.Append(line).Append('\n');
        if (ask != AskAvailability.Offered && offered.Contains(ToolCatalog.SearchCode)) text.Append(WithoutAsk).Append('\n');
        if (offered.Count != 0) text.Append('\n').Append(ToolGuidance.Mechanics.ReplaceLineEndings("\n")).Append('\n').Append(Coverage).Append('\n');
        if (offered.Contains(ToolCatalog.SearchCode) || offered.Contains(ToolCatalog.ReadFile)) text.Append(ToolCatalog.MaskedCredentials).Append('\n');

        var withheld = ToolCatalog.Tools.Where(x => !offered.Contains(x.Name)).GroupBy(x => Group(x.Permissions))
            .Select(x => $"- {x.Key}: {string.Join(", ", x.Select(tool => tool.Name))}").ToList();
        if (ask == AskAvailability.NotGranted) withheld.Add($"- Corfedo AI: {string.Join(", ", AskTools.Names)}");
        if (withheld.Count != 0) text.Append("\nThis connection does not offer these tools:\n").AppendJoin('\n', withheld).Append('\n').Append(Withheld).Append('\n');
        if (ask == AskAvailability.Off) text.Append('\n').Append(AskOff).Append('\n');
        return text.ToString().TrimEnd('\n');
    }

    // The tools of one catalog permission set, by what they read.
    private static string Group(RepositoryPermissions permissions) =>
        (permissions & RepositoryPermissions.CodeRead) != 0 ? "Code"
        : (permissions & RepositoryPermissions.DependenciesRead) != 0 ? "Dependencies"
        : (permissions & RepositoryPermissions.SecurityRead) != 0 ? "Security findings and advisories"
        : "Repositories";
}
