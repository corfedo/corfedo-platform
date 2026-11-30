using System.Text.Json.Nodes;
using Corfedo.Features.Access.Scim;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Users;

namespace Corfedo.Features.Tests.Access.Scim;

// Request shapes from the Entra ID and Okta SCIM provisioning documentation.
public sealed class ScimUserJsonTests
{
    private static readonly ScimUserValues Current = new()
    {
        UserName = "alice@contoso.test", ExternalId = "00u1", Active = true, DisplayName = "Alice", GivenName = "Alice", FamilyName = "Smith",
        Emails = [new() { Value = "alice@contoso.test", Type = "work", Primary = true }]
    };

    [Fact]
    public void A_created_user_keeps_stored_attributes_and_ignores_the_rest()
    {
        var values = ScimUserJson.Values(JsonNode.Parse("""
            {
              "schemas": ["urn:ietf:params:scim:schemas:core:2.0:User", "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User"],
              "externalId": "0a1b2c3d-0000-4000-8000-000000000001", "UserName": "Test_User_ab6490ee@contoso.test", "active": "True",
              "emails": [{ "primary": true, "type": "work", "value": "Test_User_ab6490ee@contoso.test" }],
              "meta": { "resourceType": "User" }, "name": { "formatted": "givenName familyName", "familyName": "familyName", "givenName": "givenName" },
              "roles": [], "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User": { "employeeNumber": "42" }
            }
            """));
        Assert.True(new ScimUserValues
        {
            UserName = "Test_User_ab6490ee@contoso.test", ExternalId = "0a1b2c3d-0000-4000-8000-000000000001", Active = true,
            GivenName = "givenName", FamilyName = "familyName", Formatted = "givenName familyName",
            Emails = [new() { Value = "Test_User_ab6490ee@contoso.test", Type = "work", Primary = true }]
        }.SameAs(values));
        Assert.Null(ScimUserJson.Values(JsonNode.Parse("""{ "userName": "bob" }""")).Active);
    }

    [Fact]
    public void Entra_patch_operations_apply_by_path_with_boolean_strings_and_extension_paths_ignored()
    {
        var operations = ScimUserJson.Patch(JsonNode.Parse("""
            {
              "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
              "Operations": [
                { "op": "Replace", "path": "active", "value": "False" },
                { "op": "Add", "path": "emails[type eq \"work\"].value", "value": "alice.smith@contoso.test" },
                { "op": "Add", "path": "emails[type eq \"home\"].value", "value": "alice@home.test" },
                { "op": "Replace", "path": "name.givenName", "value": "Alicia" },
                { "op": "Replace", "path": "urn:ietf:params:scim:schemas:core:2.0:User:displayName", "value": "Alicia Smith" },
                { "op": "Add", "path": "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User:employeeNumber", "value": "42" },
                { "op": "Remove", "path": "name.familyName" }
              ]
            }
            """));
        var (values, problem) = ScimUserPatching.Apply(Current, operations);
        Assert.Null(problem);
        Assert.Equal((false, "Alicia", null, "Alicia Smith"), (values!.Active, values.GivenName, values.FamilyName, values.DisplayName));
        Assert.Equal([("alice.smith@contoso.test", "work", true), ("alice@home.test", "home", false)], values.Emails.Select(x => (x.Value, x.Type, x.Primary)));
    }

    [Fact]
    public void Okta_and_pathless_operations_set_each_attribute_of_the_value()
    {
        var operations = ScimUserJson.Patch(JsonNode.Parse("""
            {
              "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
              "Operations": [{ "op": "replace", "value": { "active": false, "name.familyName": "Jones", "displayName": "Alice Jones" } }]
            }
            """));
        var (values, _) = ScimUserPatching.Apply(Current, operations);
        Assert.Equal((false, "Jones", "Alice Jones"), (values!.Active, values.FamilyName, values.DisplayName));
        // Applying the same operations again changes nothing.
        Assert.True(ScimUserPatching.Apply(values, operations).Values!.SameAs(values));
    }

    [Theory]
    [InlineData("""{ "Operations": [{ "op": "replace", "path": "active", "value": false }] }""", "invalidSyntax")]
    [InlineData("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "move", "path": "active" }] }""", "invalidSyntax")]
    [InlineData("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "remove" }] }""", "noTarget")]
    [InlineData("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "add", "path": "emails[type eq \"work\"" , "value": "x" }] }""", "invalidPath")]
    [InlineData("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "add", "path": "emails.value", "value": "x" }] }""", "invalidPath")]
    [InlineData("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "replace", "path": "active", "value": "maybe" }] }""", "invalidValue")]
    public void Malformed_patch_requests_name_their_scim_type(string body, string scimType) =>
        Assert.Equal(scimType, Assert.Throws<ScimSyntaxException>(() => ScimUserJson.Patch(JsonNode.Parse(body))).ScimType);

    [Fact]
    public void Removing_a_required_attribute_does_not_apply()
    {
        var operations = new[] { new ScimUserPatch { Op = ScimPatchOp.Remove, Attribute = ScimUserAttribute.UserName } };
        Assert.NotNull(ScimUserPatching.Apply(Current, operations).Problem);
    }

    [Fact]
    public void Filters_are_eq_comparisons_on_id_userName_or_externalId_joined_by_and()
    {
        Assert.Equal([(ScimUserFilterAttribute.UserName, "a and \"b\"@contoso.test")],
            ScimUserJson.Filter("""userName eq "a and \"b\"@contoso.test" """).Select(x => (x.Attribute, x.Value)));
        Assert.Equal([(ScimUserFilterAttribute.ExternalId, "00u1"), (ScimUserFilterAttribute.Id, "x")],
            ScimUserJson.Filter("""externalId EQ "00u1" and id eq "x" """).Select(x => (x.Attribute, x.Value)));
        Assert.Empty(ScimUserJson.Filter(null));
        foreach (var filter in new[] { """userName co "a" """, """userName eq "a" or userName eq "b" """, """displayName eq "a" """, "userName eq a" })
            Assert.Equal("invalidFilter", Assert.Throws<ScimSyntaxException>(() => ScimUserJson.Filter(filter)).ScimType);
    }
}
