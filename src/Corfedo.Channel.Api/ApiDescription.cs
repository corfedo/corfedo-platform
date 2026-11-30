using System.Text.Json;
using Corfedo.Contracts.Identity;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Corfedo.Channel.Api;

public static class ApiDescription
{
    /// <summary>Describes the public API of one workspace origin, which is also the issuer of its credentials.</summary>
    internal static IServiceCollection AddPublicApi(this IServiceCollection services, Uri origin)
    {
        var issuer = Corfedo.Contracts.Hosting.WorkspaceResources.Issuer(origin);
        var resource = Corfedo.Contracts.Hosting.WorkspaceResources.Api(origin);
        services.AddOpenApi("api-v1", options =>
        {
            options.AddSchemaTransformer((schema, context, _) =>
            {
                var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
                if (type == typeof(int) || type == typeof(uint))
                {
                    schema.Type = JsonSchemaType.Integer | (schema.Type.GetValueOrDefault() & JsonSchemaType.Null);
                    schema.Pattern = null;
                    schema.Minimum = type == typeof(uint) ? "0" : "-2147483648";
                    schema.Maximum = type == typeof(uint) ? "4294967295" : "2147483647";
                }

                if (type.IsEnum && type.Namespace == typeof(ApiDescription).Namespace)
                {
                    schema.Type = JsonSchemaType.String;
                    schema.Enum = Enum.GetNames(type)
                        .Select(name => (JsonNode)JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(name))!)
                        .ToList();
                }

                // 64-bit values and repository identities are decimal strings with a canonical pattern.
                if (type.Namespace == typeof(ApiDescription).Namespace && schema.Properties is { } properties)
                {
                    schema.AdditionalPropertiesAllowed = false;
                    foreach (var property in type.GetProperties())
                    {
                        var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
                        if (properties.TryGetValue(name, out var value) && value is OpenApiSchema field
                            && property.PropertyType == typeof(string)
                            && (IsDecimal(property.Name)
                                || (type == typeof(AiCitedRepository) && property.Name == "Id")
                                || (type == typeof(SavedContext) && property.Name == "Revision")
                                || (type == typeof(ChangeSavedContext) && property.Name == "Revision")))
                        {
                            var signed = property.Name is "SnapshotRevision";
                            field.Pattern = signed ? "^(0|-?[1-9][0-9]*)$" : "^(0|[1-9][0-9]*)$";
                            field.MaxLength = 20;
                            field.Description = signed ? "Canonical Int64 decimal string (-9223372036854775808 through 9223372036854775807)."
                                : "Canonical UInt64 decimal string (0 through 18446744073709551615).";
                            if (property.Name is "RepositoryId" || (type == typeof(AiCitedRepository) && property.Name == "Id"))
                            {
                                field.Pattern = "^[1-9][0-9]*$";
                                field.MaxLength = 19;
                                field.Description = "Positive Int64 repository identity (1 through 9223372036854775807).";
                            }
                        }
                    }
                }
                return Task.CompletedTask;
            });

            options.AddOperationTransformer((operation, _, _) =>
            {
                // Routing accepts all media types for admission; the handler accepts JSON bodies only.
                operation.RequestBody?.Content?.Remove("*/*");
                return Task.CompletedTask;
            });

            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new()
                {
                    Title = "Corfedo public search API",
                    Version = "1",
                    Description = "Tenant context comes from the presented API credential. Saved contexts (/contexts) are named "
                        + "repository sets used as context: scope and AI sources; corfedo:tenant:contexts:read lists "
                        + "them, corfedo:tenant:contexts:write manages the caller's own and corfedo:tenant:workspace-contexts:write "
                        + "the workspace's. AI endpoints (corfedo:ai:invoke) send messages to Corfedo AI and stream "
                        + "its runs as server-sent events whose event name equals the event's type; heartbeats are "
                        + "SSE comment lines sent at least every 15 seconds, and closing a stream never cancels its "
                        + "run. Search (POST /search) reads one query syntax: words, such as a behavior description "
                        + "or identifiers, \"quoted phrases\" and /regular expressions/, which match exactly, the operators "
                        + "AND, OR and NOT in uppercase, and the filters content:, file:, language:, sym:, kind:, case:, "
                        + "type:, patterntype:, select:repo, select:symbol, repo:, org:, context:, depends_on:, affected_by:, "
                        + "archived:, fork: and visibility:, case-insensitive by default; scope filters apply to the "
                        + "whole query and there is no revision, diff or commit search. Results come most relevant "
                        + "first, a page at a time. Result types are file, path, repository and symbol. Dependency "
                        + "reads (corfedo:repositories:dependencies:read) list a repository's packages and where packages "
                        + "are used; security reads (corfedo:repositories:security:read) list findings and advisories. "
                        + "They name repositories, and reads with a text form answer Accept: text/plain with the record "
                        + "text the read tools return. Search pages use the live index; exact reads preserve build "
                        + "identity. Path and repository results omit content. File-match ranges and chunk highlights "
                        + "are bounded, with separate truncation flags. All 64-bit values are canonical decimal strings. "
                        + "Response enums and unions are open sets: later versions add labels and kinds, so a reader "
                        + "accepts a label or kind it does not know and keeps its text. Requests are closed: an unknown "
                        + "label or kind is rejected. Byte ranges are half-open UTF-8 offsets; lines are zero-based.",
                    License = new() { Name = "Apache-2.0", Identifier = "Apache-2.0" }
                };
                document.Servers = [];
                document.Components ??= new();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["corfedoOAuth"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.OAuth2,
                        Description = $"Corfedo-issued bearer credential for the workspace's API resource, such as {resource.AbsoluteUri}; "
                            + "the workspace host is the issuer. Public clients identify themselves with a Client ID Metadata Document URL "
                            + "and use PKCE S256; service clients use private_key_jwt. Browser cookies and MCP-resource credentials are not "
                            + "accepted.",
                        Flows = new()
                        {
                            AuthorizationCode = new()
                            {
                                AuthorizationUrl = new Uri(issuer, IssuerPaths.Authorize),
                                TokenUrl = new Uri(issuer, IssuerPaths.Token),
                                RefreshUrl = new Uri(issuer, IssuerPaths.Token),
                                Scopes = Scopes()
                            },
                            ClientCredentials = new() { TokenUrl = new Uri(issuer, IssuerPaths.Token), Scopes = Scopes() }
                        }
                    }
                };

                foreach (var path in document.Paths.Values)
                    foreach (var operation in path.Operations!.Values)
                    {
                        operation.Security = [new OpenApiSecurityRequirement
                        {
                            [new OpenApiSecuritySchemeReference("corfedoOAuth", document)] = operation.OperationId switch
                            {
                                "getConnection" => [],
                                "sendAiMessage" => ["corfedo:ai:invoke", "corfedo:repositories:code:read"],
                                { } id when AiOperations.Contains(id) => ["corfedo:ai:invoke"],
                                { } id when DependencyOperations.Contains(id) => ["corfedo:repositories:dependencies:read"],
                                { } id when SecurityOperations.Contains(id) => ["corfedo:repositories:security:read"],
                                "listContexts" or "getContext" => [ContextsRead, "corfedo:repositories:code:read"],
                                { } id when ContextWrites.Contains(id) => [ContextsWrite, "corfedo:repositories:code:read"],
                                _ => ["corfedo:repositories:code:read"]
                            }
                        }];

                        // Workspace contexts are written with their own scope instead of the personal one.
                        if (ContextWrites.Contains(operation.OperationId!))
                        {
                            operation.Security.Add(new OpenApiSecurityRequirement
                            {
                                [new OpenApiSecuritySchemeReference("corfedoOAuth", document)] =
                                    [WorkspaceContextsWrite, "corfedo:repositories:code:read"]
                            });
                        }

                        // Response headers every operation shares.
                        foreach (var response in operation.Responses!.Values.OfType<OpenApiResponse>())
                        {
                            response.Headers ??= new Dictionary<string, IOpenApiHeader>();
                            response.Headers["X-Correlation-ID"] = new OpenApiHeader
                            {
                                Description = "Server-generated request correlation UUID.",
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" }
                            };
                        }
                        operation.Responses["401"].Headers!["WWW-Authenticate"] = new OpenApiHeader
                        {
                            Description = "Bearer challenge; invalid presented credentials include invalid_token.",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                        };
                        foreach (var status in new[] { "429", "503" })
                            operation.Responses[status].Headers!["Retry-After"] = new OpenApiHeader
                            {
                                Description = "Minimum delay in seconds; partial results are not retried automatically.",
                                Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Minimum = "1" }
                            };

                        // Operation-specific media types, headers and parameters.
                        if (ApiEndpoints.TextOperations.Contains(operation.OperationId)
                            && operation.Responses["200"] is OpenApiResponse { Content: { } text })
                            text["text/plain"] = new OpenApiMediaType
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = JsonSchemaType.String,
                                    Description = "The record text the read tools return, sent when the request prefers text/plain to application/json."
                                }
                            };
                        if (operation.OperationId is "listDependencies" or "getSecurityFinding")
                            operation.Responses["200"].Headers![ApiEndpoints.CoverageHeader] = new OpenApiHeader
                            {
                                Description = "The repository's coverage state, the JSON body's state or coverageState, in either format.",
                                Required = true,
                                Schema = new OpenApiSchemaReference(
                                    operation.OperationId == "listDependencies" ? "DependencyCoverageState" : "RepositorySecurityState", document)
                            };
                        if (operation.OperationId == "deleteContext")
                        {
                            (operation.Parameters ??= []).Add(new OpenApiParameter
                            {
                                Name = "revision",
                                In = ParameterLocation.Query,
                                Required = true,
                                Description = "The context's current revision.",
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Pattern = "^[1-9][0-9]*$", MaxLength = 19 }
                            });
                        }
                        if (operation.OperationId == "listRepositories")
                        {
                            operation.Parameters =
                            [
                                new OpenApiParameter
                                {
                                    Name = "limit",
                                    In = ParameterLocation.Query,
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Integer,
                                        Minimum = "1",
                                        Maximum = "100",
                                        Default = JsonValue.Create(25)
                                    }
                                },
                                new OpenApiParameter
                                {
                                    Name = "cursor",
                                    In = ParameterLocation.Query,
                                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                                }
                            ];
                        }
                    }
                AiEvents(document);
                return Task.CompletedTask;
            });
        });
        return services;
    }

    private const string AiScope = "Send AI messages and read the caller's AI conversations";
    private const string ContextsRead = "corfedo:tenant:contexts:read", ContextsWrite = "corfedo:tenant:contexts:write",
        WorkspaceContextsWrite = "corfedo:tenant:workspace-contexts:write";

    private static readonly string[] ContextWrites = ["createContext", "changeContext", "deleteContext"];

    private static Dictionary<string, string> Scopes() => new()
    {
        ["corfedo:repositories:code:read"] = "Read authorized repositories and code",
        ["corfedo:repositories:dependencies:read"] = "Read the dependencies of authorized repositories and where packages are used",
        ["corfedo:repositories:security:read"] = "Read security findings of authorized repositories and advisories",
        ["corfedo:ai:invoke"] = AiScope,
        [ContextsRead] = "Read saved contexts",
        [ContextsWrite] = "Manage your saved contexts",
        [WorkspaceContextsWrite] = "Manage workspace contexts"
    };

    private static readonly string[] DependencyOperations = ["listDependencies", "completePackages", "getPackageUsage", "listPackageUses"];

    private static readonly string[] SecurityOperations =
        ["listSecurityFindings", "getSecurityFinding", "listPackageFindings", "listAdvisories", "getAdvisory"];

    private static readonly string[] AiOperations = ["sendAiMessage", "submitAiToolResults", "streamAiRunEvents", "getAiRun", "cancelAiRun", "listAiProfiles",
        "listAiConversations", "getAiConversation", "deleteAiConversation"];

    // AiRunEvent is a oneOf of the event schemas, each fixing its type with const. A streaming response's text/event-stream media type names
    // the union in x-corfedo-events; the run read returns the run.snapshot event.
    private static void AiEvents(OpenApiDocument document)
    {
        var schemas = document.Components!.Schemas!;
        var union = (OpenApiSchema)schemas["AiRunEvent"];
        union.OneOf = union.AnyOf;
        union.AnyOf = null;
        foreach (var (type, reference) in union.Discriminator!.Mapping!)
        {
            var member = (OpenApiSchema)schemas[reference.Reference.Id!];
            member.Properties!["type"] = new OpenApiSchema { Type = JsonSchemaType.String, Const = type };
            member.Required ??= new HashSet<string>();
            member.Required.Add("type");
        }

        foreach (var path in document.Paths.Values)
            foreach (var operation in path.Operations!.Values)
            {
                IOpenApiParameter[] parameters = operation.OperationId switch
                {
                    "streamAiRunEvents" =>
                    [
                        new OpenApiParameter
                        {
                            Name = "after",
                            In = ParameterLocation.Query,
                            Description = "The last sequence the caller holds; without it the stream starts with run.snapshot.",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String, Pattern = "^(0|[1-9][0-9]*)$" }
                        },
                        new OpenApiParameter
                        {
                            Name = "Last-Event-ID",
                            In = ParameterLocation.Header,
                            Description = "The cursor when after is absent.",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String, Pattern = "^(0|[1-9][0-9]*)$" }
                        }
                    ],
                    "listAiConversations" =>
                    [
                        new OpenApiParameter
                        {
                            Name = "limit",
                            In = ParameterLocation.Query,
                            Schema = new OpenApiSchema
                            {
                                Type = JsonSchemaType.Integer,
                                Minimum = "1",
                                Maximum = "100",
                                Default = JsonValue.Create(50)
                            }
                        },
                        new OpenApiParameter
                        {
                            Name = "cursor",
                            In = ParameterLocation.Query,
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                        }
                    ],
                    "getAiConversation" =>
                    [
                        new OpenApiParameter
                        {
                            Name = "limit",
                            In = ParameterLocation.Query,
                            Schema = new OpenApiSchema
                            {
                                Type = JsonSchemaType.Integer,
                                Minimum = "1",
                                Maximum = "50",
                                Default = JsonValue.Create(20)
                            }
                        },
                        new OpenApiParameter
                        {
                            Name = "beforeOrdinal",
                            In = ParameterLocation.Query,
                            Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Minimum = "2" }
                        }
                    ],
                    _ => []
                };
                foreach (var parameter in parameters)
                    (operation.Parameters ??= []).Add(parameter);

                if (!operation.Responses!.TryGetValue("200", out var ok) || ok is not OpenApiResponse { Content: { } content }) continue;
                if (operation.OperationId == "getAiRun")
                    content["application/json"].Schema = new OpenApiSchemaReference(union.Discriminator.Mapping["run.snapshot"].Reference.Id!, document);
                if (!content.TryGetValue("text/event-stream", out var stream)) continue;
                stream.Schema = new OpenApiSchema { Type = JsonSchemaType.String };
                stream.Extensions = new Dictionary<string, IOpenApiExtension>
                {
                    ["x-corfedo-events"] = new JsonNodeExtension(new JsonObject { ["$ref"] = "#/components/schemas/AiRunEvent" })
                };
            }
    }

    private static bool IsDecimal(string name) => name is "RepositoryId" or "MaximumWorkUnits" or "Start" or "End"
        or "StartByte" or "EndByte" or "WorkUnits" or "FileSizeBytes" or "SizeBytes"
        or "SnapshotRevision" or "Count" or "TotalLines" or "Sequence" or "After" or "InputTokens" or "OutputTokens" or "CachedInputTokens"
        or "Declarations";
}
