using System.Text.Json.Nodes;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Groups;

namespace Corfedo.Features.Tests.Access.Scim;

// Request shapes from the Entra ID and Okta SCIM provisioning documentation.
public sealed class ScimGroupJsonTests
{
    private static readonly Guid Ann = Guid.Parse("0a1b2c3d-0000-4000-8000-000000000001"), Bo = Guid.Parse("0a1b2c3d-0000-4000-8000-000000000002"),
        Cy = Guid.Parse("0a1b2c3d-0000-4000-8000-000000000003");

    [Fact]
    public void A_created_group_keeps_its_name_external_id_and_member_ids()
    {
        var values = ScimGroupJson.Values(JsonNode.Parse($$"""
            {
              "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "externalId": "8aa1a0c0-c4c3-4bc0-b4a5-2ef676900159",
              "displayName": "Group1DisplayName", "meta": { "resourceType": "Group" },
              "members": [{ "value": "{{Ann}}", "display": "Ann" }, { "value": "{{Bo}}" }]
            }
            """));
        Assert.Equal(("Group1DisplayName", "8aa1a0c0-c4c3-4bc0-b4a5-2ef676900159"), (values.DisplayName, values.ExternalId));
        Assert.Equal([Ann, Bo], values.Members!);
        // A body without members leaves them as they are.
        Assert.Null(ScimGroupJson.Values(JsonNode.Parse("""{ "displayName": "Ops" }""")).Members);
        var invalid = Assert.Throws<ScimSyntaxException>(() => ScimGroupJson.Values(JsonNode.Parse("""{ "displayName": "Ops", "members": [{ "value": "u1" }] }""")));
        Assert.Equal("invalidValue", invalid.ScimType);
        // A string escape that is not valid UTF-16 is a syntax error, not a failure of the endpoint.
        foreach (var body in new[] { "{ \"displayName\": \"\\ud800\" }", "{ \"\\udc00\": \"Ops\" }", "{ \"members\": [{ \"value\": \"\\ud800\" }] }" })
            Assert.Equal("invalidSyntax", Assert.Throws<ScimSyntaxException>(() => ScimJson.Parse(System.Text.Encoding.UTF8.GetBytes(body))).ScimType);
        Assert.Equal("invalidFilter", Assert.Throws<ScimSyntaxException>(() => ScimJson.FilterValue("\"\\ud800\"")).ScimType);
    }

    [Fact]
    public void Entra_and_Okta_patch_operations_change_the_name_and_add_replace_and_remove_members()
    {
        // Entra ID: members added and removed by path with value lists, the name replaced by path.
        var entra = ScimGroupJson.Patch(JsonNode.Parse($$"""
            {
              "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
              "Operations": [
                { "op": "Add", "path": "members", "value": [{ "value": "{{Bo}}" }, { "value": "{{Cy}}" }] },
                { "op": "Remove", "path": "members", "value": [{ "value": "{{Ann}}" }] },
                { "op": "Replace", "path": "displayName", "value": "Renamed" }
              ]
            }
            """));
        var current = new ScimGroupValues { DisplayName = "Group1", ExternalId = "g1" };
        var (values, problem) = ScimGroupPatching.Apply(current, [Ann, Bo], entra);
        Assert.Null(problem);
        Assert.Equal(("Renamed", "g1"), (values!.DisplayName, values.ExternalId));
        Assert.Equal([Bo, Cy], values.Members!);

        // Okta: the name replaced without a path, one member removed through a value filter.
        var okta = ScimGroupJson.Patch(JsonNode.Parse($$"""
            {
              "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
              "Operations": [
                { "op": "replace", "value": { "id": "abf4dd94-a4c0-4f67-89c9-76b03340cb9b", "displayName": "Test SCIMv2" } },
                { "op": "remove", "path": "members[value eq \"{{Bo}}\"]" }
              ]
            }
            """));
        (values, problem) = ScimGroupPatching.Apply(current, [Ann, Bo], okta);
        Assert.Equal("Test SCIMv2", values!.DisplayName);
        Assert.Equal([Ann], values.Members!);

        // Members replaced, then all removed; the name cannot be removed.
        var replaced = ScimGroupJson.Patch(JsonNode.Parse($$"""
            { "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "replace", "path": "members", "value": [{ "value": "{{Cy}}" }] }] }
            """));
        Assert.Equal([Cy], ScimGroupPatching.Apply(current, [Ann, Bo], replaced).Values!.Members!);
        var cleared = ScimGroupJson.Patch(JsonNode.Parse("""
            { "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "remove", "path": "members" }] }
            """));
        Assert.Empty(ScimGroupPatching.Apply(current, [Ann, Bo], cleared).Values!.Members!);
        var unnamed = ScimGroupJson.Patch(JsonNode.Parse("""
            { "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "remove", "path": "displayName" }] }
            """));
        Assert.NotNull(ScimGroupPatching.Apply(current, [], unnamed).Problem);
        var filtered = Assert.Throws<ScimSyntaxException>(() => ScimGroupJson.Patch(JsonNode.Parse($$"""
            { "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "add", "path": "members[value eq \"{{Ann}}\"]", "value": [] }] }
            """)));
        Assert.Equal("invalidPath", filtered.ScimType);
    }

    [Fact]
    public void Lookups_filter_by_name_and_may_exclude_members()
    {
        var conditions = ScimGroupJson.Filter("displayName eq \"Group1DisplayName\" and externalId eq \"g1\"");
        Assert.Equal([(ScimGroupFilterAttribute.DisplayName, "Group1DisplayName"), (ScimGroupFilterAttribute.ExternalId, "g1")],
            conditions.Select(x => (x.Attribute, x.Value)));
        Assert.Equal("invalidFilter", Assert.Throws<ScimSyntaxException>(() => ScimGroupJson.Filter("displayName co \"Group\"")).ScimType);
        Assert.True(ScimGroupJson.ExcludesMembers("members"));
        Assert.True(ScimGroupJson.ExcludesMembers("urn:ietf:params:scim:schemas:core:2.0:Group:members, externalId"));
        Assert.False(ScimGroupJson.ExcludesMembers("externalId"));
        var directory = new Uri("https://acme.corfedo.test/scim/v2/d/");
        var resource = ScimGroupJson.Resource(new() { GroupId = Cy, DisplayName = "Ops", Members = [Ann] }, directory, members: false);
        Assert.Null(resource["members"]);
        Assert.Equal($"https://acme.corfedo.test/scim/v2/d/Groups/{Cy:D}", (string?)resource["meta"]!["location"]);
    }
}
