using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Microsoft.Extensions.AI;

namespace Corfedo.Tools.Arguments;

/// <summary>
/// Reads tool call arguments into argument records and generates the records' JSON Schemas, with snake_case names. Every tool's arguments,
/// whoever serves the tool, are read and described with the same strict options.
/// </summary>
public static class ToolArguments
{
    // Strict options: snake_case names and enum values, required members and no unknown members.
    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static readonly AIJsonSchemaCreateOptions Schema = new()
    {
        IncludeSchemaKeyword = false,
        TransformOptions = new() { DisallowAdditionalProperties = true }
    };

    /// <summary>
    /// Reads a tool call's arguments and validates their annotations; an invalid call fails with <see cref="FailureCode.InvalidArgument"/>
    /// and a message the model can correct the call from.
    /// </summary>
    public static T Read<T>(string arguments) where T : class
    {
        T? value;
        try
        {
            value = JsonSerializer.Deserialize<T>(arguments, Options);
        }
        catch (JsonException error)
        {
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"The arguments do not match the tool's parameters{(error.Path is { Length: > 1 } path ? " at " + path : "")}.{Parameters<T>()}");
        }

        if (value is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "The arguments must be a JSON object.");
        var errors = new List<ValidationResult>();
        if (!Validator.TryValidateObject(value, new ValidationContext(value), errors, validateAllProperties: true))
            throw new OperationFailure(FailureCode.InvalidArgument, string.Join(" ", errors.Select(Message)));
        return value;
    }

    // The parameters a call may pass, so a model that passed another one sees what the tool takes.
    private static string Parameters<T>() where T : class =>
        Options.GetTypeInfo(typeof(T)).Properties is { Count: > 0 } properties
            ? " The parameters are " + string.Join(", ", properties.Select(x => x.IsRequired ? x.Name + " (required)" : x.Name)) + "."
            : "";

    /// <summary>The JSON Schema of an argument record.</summary>
    public static JsonElement SchemaOf<T>() where T : class => AIJsonUtilities.CreateJsonSchema(typeof(T), serializerOptions: Options, inferenceOptions: Schema);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    // Annotation messages name the C# property; the model knows the parameter by its JSON name.
    private static string? Message(ValidationResult error) => error.MemberNames.Aggregate(error.ErrorMessage,
        (message, member) => message?.Replace(member, JsonNamingPolicy.SnakeCaseLower.ConvertName(member), StringComparison.Ordinal));
}
