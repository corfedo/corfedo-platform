using System.Text.Json;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Corfedo.Channel.Mcp;

internal static class McpErrors
{
    // An argument failure's message says which argument to correct; other failures use the fixed message of their code.
    internal static CallToolResult Failure(OperationFailure failure, RequestContext<CallToolRequestParams> context) =>
        Failure(failure.Code, context, failure.Candidates, failure.Code == FailureCode.InvalidArgument ? failure.Message : null);

    internal static CallToolResult Failure(FailureCode code, RequestContext<CallToolRequestParams> context, IReadOnlyList<string>? candidates = null,
        string? detail = null)
    {
        var message = detail ?? code switch
        {
            FailureCode.InvalidArgument => "The tool arguments contain an invalid value.",
            FailureCode.Unauthenticated => "A valid credential is required.",
            FailureCode.PermissionDenied => "Current access does not permit this operation.",
            FailureCode.Conflict => "The request conflicts with current state.",
            FailureCode.RevisionChanged => "The resource changed after it was read. Read it again before changing it.",
            FailureCode.AlreadyExists => "Another resource already has this name.",
            FailureCode.ContinuationExpired => "The continuation has expired. Start a new request.",
            FailureCode.ResourceExhausted => "The operation exceeds available capacity.",
            FailureCode.Unavailable => "The operation is temporarily unavailable.",
            FailureCode.DeadlineExceeded => "The operation deadline was exceeded.",
            FailureCode.NotFound or FailureCode.ConversationDeleted => "The requested resource is unavailable.",
            FailureCode.RepositoryNotFound => "No repository with this name is available.",
            FailureCode.AmbiguousRepository => "Several repositories have this name; use a canonical name.",
            FailureCode.NetworkNotAllowed => "This network is not allowed for this workspace.",
            FailureCode.FailedPrecondition => "The installation's configuration does not allow this operation.",
            _ => "The operation failed."
        };
        return Result(new()
        {
            Code = code.PublicName(), Message = message, CorrelationId = CorrelationId(context), RetryAfterSeconds = code.RetryAfterSeconds(),
            Candidates = code is FailureCode.AmbiguousRepository or FailureCode.RepositoryNotFound ? candidates ?? [] : null
        });
    }

    /// <summary>A failure of its own code, such as an AI start that started nothing.</summary>
    internal static CallToolResult Typed<TParams>(string code, string message, RequestContext<TParams> context) =>
        Result(new() { Code = code, Message = message, CorrelationId = CorrelationId(context) });

    /// <summary>A read of a revision that is no longer served, with the short serving revision to read instead.</summary>
    internal static CallToolResult Stale(string? currentRevision, RequestContext<CallToolRequestParams> context) => Result(new()
    {
        Code = "stale_revision", Message = "This revision is no longer served; read the current revision instead.", CorrelationId = CorrelationId(context),
        CurrentRevision = currentRevision
    });

    private static string CorrelationId<TParams>(RequestContext<TParams> context) =>
        context.Services?.GetService<IHttpContextAccessor>()?.HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("D");

    private static CallToolResult Result(McpFailure failure) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = JsonSerializer.Serialize(failure, McpJson.Options) }] };
}
