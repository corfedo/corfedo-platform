using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.AI;
using Shared = Corfedo.Tools.Arguments.ToolArguments;

namespace Corfedo.Ai.Prompts;

// The arguments of the agent-only tools. Their JSON Schemas are generated from these records, and model tool calls are read back into them
// with the same strict binder as the shared catalog's arguments.

public enum DelegateMode { Fresh, Fork }

public sealed record DelegateArguments
{
    [Description("A self-contained task for the subagent."), StringLength(20000, MinimumLength = 1)]
    public required string Task { get; init; }
    [Description("fresh starts the subagent from the task only; fork also gives it this conversation so far.")]
    public DelegateMode? Mode { get; init; }
}

public sealed record RunScriptArguments
{
    [Description("The body of an async JavaScript function; its return value is the result."), StringLength(Corfedo.Contracts.Ai.RunAgentScriptRequest.MaximumCodeBytes, MinimumLength = 1)]
    public required string Code { get; init; }
}

/// <summary>Reads and declares the agent-only tools with the shared argument binder.</summary>
internal static class ToolArguments
{
    /// <inheritdoc cref="Shared.Read{T}"/>
    public static T Read<T>(string arguments) where T : class => Shared.Read<T>(arguments);

    public static AIFunctionDeclaration Declare<T>(string name, string description) where T : class =>
        AIFunctionFactory.CreateDeclaration(name, description, Shared.SchemaOf<T>());
}
