using System.Text.Json.Nodes;

namespace Corfedo.Features.Access.Scim.Endpoint;

/// <summary>
/// The discovery documents of RFC 7643 §5–7. They describe only what a directory stores: the User resource with <c>userName</c>,
/// <c>name</c>, <c>displayName</c>, <c>active</c> and <c>emails</c>, and the Group resource with <c>displayName</c> and <c>members</c>.
/// Other attributes, including the enterprise extension, are accepted and not stored, so they are not described. Bulk, sorting, ETags and
/// password change are not supported.
/// </summary>
internal static class ScimDiscovery
{
    public const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    public const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";
    public const string ListSchema = "urn:ietf:params:scim:api:messages:2.0:ListResponse";
    public const int MaximumResults = 200;
    private const string ConfigSchema = "urn:ietf:params:scim:schemas:core:2.0:ServiceProviderConfig";
    private const string ResourceTypeSchema = "urn:ietf:params:scim:schemas:core:2.0:ResourceType";
    private const string SchemaSchema = "urn:ietf:params:scim:schemas:core:2.0:Schema";

    public static JsonObject ServiceProviderConfig(Uri directory) => new()
    {
        ["schemas"] = new JsonArray(ConfigSchema),
        ["patch"] = new JsonObject { ["supported"] = true },
        ["bulk"] = new JsonObject { ["supported"] = false, ["maxOperations"] = 0, ["maxPayloadSize"] = 0 },
        ["filter"] = new JsonObject { ["supported"] = true, ["maxResults"] = MaximumResults },
        ["changePassword"] = new JsonObject { ["supported"] = false },
        ["sort"] = new JsonObject { ["supported"] = false },
        ["etag"] = new JsonObject { ["supported"] = false },
        ["authenticationSchemes"] = new JsonArray(new JsonObject
        {
            ["type"] = "oauthbearertoken", ["name"] = "Bearer token", ["primary"] = true,
            ["description"] = "A directory credential created on the connection's Provisioning page."
        }),
        ["meta"] = Meta("ServiceProviderConfig", new Uri(directory, "ServiceProviderConfig"))
    };

    /// <summary>The resource types by their identifier.</summary>
    public static IReadOnlyList<(string Id, Func<Uri, JsonObject> Document)> ResourceTypes { get; } =
    [
        ("User", directory => new JsonObject
        {
            ["schemas"] = new JsonArray(ResourceTypeSchema), ["id"] = "User", ["name"] = "User", ["endpoint"] = "/Users",
            ["description"] = "A person the directory provisions into the workspace.", ["schema"] = UserSchema,
            ["meta"] = Meta("ResourceType", new Uri(directory, "ResourceTypes/User"))
        }),
        ("Group", directory => new JsonObject
        {
            ["schemas"] = new JsonArray(ResourceTypeSchema), ["id"] = "Group", ["name"] = "Group", ["endpoint"] = "/Groups",
            ["description"] = "A group of the directory's users in the workspace.", ["schema"] = GroupSchema,
            ["meta"] = Meta("ResourceType", new Uri(directory, "ResourceTypes/Group"))
        })
    ];

    /// <summary>The schemas by their identifier.</summary>
    public static IReadOnlyList<(string Id, Func<Uri, JsonObject> Document)> Schemas { get; } =
    [
        (UserSchema, directory => new JsonObject
        {
            ["schemas"] = new JsonArray(SchemaSchema), ["id"] = UserSchema, ["name"] = "User", ["description"] = "User account",
            ["attributes"] = new JsonArray(
                Attribute("userName", "string", "Unique identifier for the user in the directory.", required: true, uniqueness: "server"),
                Complex("name", "The components of the user's name.", multiValued: false,
                    Attribute("formatted", "string", "The full name."),
                    Attribute("familyName", "string", "The family name."),
                    Attribute("givenName", "string", "The given name.")),
                Attribute("displayName", "string", "The name displayed in the workspace."),
                Attribute("active", "boolean", "Whether the user has access to the workspace."),
                Complex("emails", "Email addresses of the user.", multiValued: true,
                    Attribute("value", "string", "The email address."),
                    Attribute("type", "string", "A label such as work or home."),
                    Attribute("primary", "boolean", "Whether this is the primary address."))),
            ["meta"] = Meta("Schema", new Uri(directory, "Schemas/" + UserSchema))
        }),
        (GroupSchema, directory => new JsonObject
        {
            ["schemas"] = new JsonArray(SchemaSchema), ["id"] = GroupSchema, ["name"] = "Group", ["description"] = "Group",
            ["attributes"] = new JsonArray(
                Attribute("displayName", "string", "The group's name, unique among the workspace's groups.", required: true, uniqueness: "server"),
                Complex("members", "The directory's users in the group.", multiValued: true,
                    Attribute("value", "string", "The id of a user of this directory."),
                    Attribute("$ref", "reference", "The URI of the user."))),
            ["meta"] = Meta("Schema", new Uri(directory, "Schemas/" + GroupSchema))
        })
    ];

    public static JsonObject List(IEnumerable<JsonObject> resources)
    {
        var items = new JsonArray([.. resources]);
        return new()
        {
            ["schemas"] = new JsonArray(ListSchema), ["totalResults"] = items.Count, ["itemsPerPage"] = items.Count, ["startIndex"] = 1,
            ["Resources"] = items
        };
    }

    private static JsonObject Meta(string resourceType, Uri location) => new() { ["resourceType"] = resourceType, ["location"] = location.AbsoluteUri };

    private static JsonObject Attribute(string name, string type, string description, bool required = false, string uniqueness = "none") => new()
    {
        ["name"] = name, ["type"] = type, ["multiValued"] = false, ["description"] = description, ["required"] = required,
        ["caseExact"] = false, ["mutability"] = "readWrite", ["returned"] = "default", ["uniqueness"] = uniqueness
    };

    private static JsonObject Complex(string name, string description, bool multiValued, params JsonObject[] subAttributes) => new()
    {
        ["name"] = name, ["type"] = "complex", ["multiValued"] = multiValued, ["description"] = description, ["required"] = false,
        ["mutability"] = "readWrite", ["returned"] = "default", ["uniqueness"] = "none", ["subAttributes"] = new JsonArray(subAttributes)
    };
}
