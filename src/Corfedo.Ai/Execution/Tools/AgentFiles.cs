using Corfedo.Ai.Execution.Claims;
using Corfedo.Ai.Files;
using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;

namespace Corfedo.Ai.Execution.Tools;

/// <summary>
/// Executes the file tool calls of the AI executor: reads go to the database, and a write commits its version before the call returns, so
/// the result names the committed version. A direct call's write is the invocation's only write, at position 0. return_artifact commits the
/// artifact before the call returns.
/// </summary>
public sealed class AgentFiles(OperationInvoker invoker)
{
    internal async Task<ToolOutcome> ExecuteAsync(AgentClaim claim, Guid invocation, string name, string arguments, CancellationToken cancellationToken)
    {
        var (tenant, run) = (claim.Fence.TenantId, claim.Fence.RunId);
        try
        {
            switch (name)
            {
                case FileTools.List:
                {
                    var list = ToolArguments.Read<FilesListArguments>(arguments);
                    var page = list.Page ?? 1;
                    var files = await invoker.InvokeSystemAsync(new ListConversationFiles
                    {
                        TenantId = tenant, RunId = run, Prefix = list.Path, Skip = (page - 1) * FileTools.PageSize, Take = FileTools.PageSize
                    }, cancellationToken);
                    return new() { Content = FileResults.ListText(files.Files, files.Total, page), ResultCount = files.Files.Count };
                }
                case FileTools.Read:
                {
                    var read = ToolArguments.Read<FilesReadArguments>(arguments);
                    if (read.EndLine < read.StartLine) return ToolOutcome.Failure(FailureCode.InvalidArgument, "end_line must not be before start_line.");
                    var file = await invoker.InvokeSystemAsync(new ReadConversationFile { TenantId = tenant, RunId = run, Path = read.Path, Version = read.Version }, cancellationToken);
                    if (file is null) return ToolOutcome.Failure(FileResults.NotFound(read.Path, read.Version));
                    var window = FileResults.Cut(ConversationFiles.Text(file.Content), file.LineCount, read.StartLine, read.EndLine);
                    return new() { Content = FileResults.ReadText(file, window), ResultCount = 1 };
                }
                case FileTools.Write:
                {
                    var write = ToolArguments.Read<FilesWriteArguments>(arguments);
                    return await WriteAsync(new()
                    {
                        TenantId = tenant, RunId = run, ToolInvocationId = invocation, Position = 0, Path = write.Path, Version = write.Version,
                        Content = write.Content, Mode = write.Mode ?? FileWriteMode.Replace, MediaType = write.MediaType
                    }, cancellationToken);
                }
                case FileTools.Edit:
                {
                    var edit = ToolArguments.Read<FilesEditArguments>(arguments);
                    return await WriteAsync(new()
                    {
                        TenantId = tenant, RunId = run, ToolInvocationId = invocation, Position = 0, Path = edit.Path, Version = edit.Version,
                        Edits = [.. edit.Edits.Select(FileTools.Replacement)]
                    }, cancellationToken);
                }
                case FileTools.ReturnArtifact:
                {
                    var artifact = ToolArguments.Read<ReturnArtifactArguments>(arguments);
                    return await invoker.InvokeSystemAsync(new ReturnConversationArtifact
                    {
                        Return = new()
                        {
                            TenantId = tenant, RunId = run, ToolInvocationId = invocation, Path = artifact.Path, Version = artifact.Version,
                            Name = artifact.Name, Format = artifact.Format
                        }
                    }, cancellationToken) switch
                    {
                        null => ToolOutcome.Failure(FailureCode.Unavailable, "The run is no longer open."),
                        { Refused: { } refusal } => ToolOutcome.Failure(FileResults.Failure(refusal)),
                        { Returned: { } returned } => new() { Content = FileResults.ReturnedText(returned), ResultCount = 1 },
                        _ => throw new InvalidOperationException("An artifact return has an outcome.")
                    };
                }
                default: throw new ArgumentOutOfRangeException(nameof(name), name, "Not a file tool.");
            }
        }
        catch (OperationFailure failure) { return ToolOutcome.Failure(ToolFailures.Of(failure)); }
    }

    private async Task<ToolOutcome> WriteAsync(FileWrite write, CancellationToken cancellationToken) =>
        await invoker.InvokeSystemAsync(new WriteConversationFile { Write = write }, cancellationToken) switch
        {
            null => ToolOutcome.Failure(FailureCode.Unavailable, "The run is no longer open."),
            { Refused: { } refusal } => ToolOutcome.Failure(FileResults.Failure(refusal)),
            { Written: { } written } => new() { Content = FileResults.WrittenText(written), ResultCount = 1 },
            _ => throw new InvalidOperationException("A file write has an outcome.")
        };
}
