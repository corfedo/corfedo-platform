using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.Admission;

namespace Corfedo.Identity.Tests.Admission;

public sealed class AdmissionEvaluationTests
{
    private static readonly SignInAdmissionCondition[] Conditions =
    [
        new() { Claim = "department", Kind = SignInConditionKind.Equals, Value = "engineering" },
        new() { Claim = "groups", Kind = SignInConditionKind.Contains, Value = "corfedo" }
    ];

    [Theory]
    [InlineData(new[] { "engineering" }, new[] { "corfedo" }, true)]
    [InlineData(new[] { "engineering" }, new[] { "staff", "corfedo", "admins" }, true)]
    // Equals needs exactly one value; a second value of the claim fails it even when one matches.
    [InlineData(new[] { "engineering", "sales" }, new[] { "corfedo" }, false)]
    [InlineData(new[] { "sales" }, new[] { "corfedo" }, false)]
    [InlineData(new[] { "engineering" }, new[] { "staff" }, false)]
    [InlineData(new string[0], new[] { "corfedo" }, false)]
    public void Every_condition_must_hold(string[] department, string[] groups, bool admitted)
    {
        var claims = new Dictionary<string, string[]> { ["department"] = department, ["groups"] = groups, ["unrelated"] = ["x"] };
        var recorded = AdmissionEvaluation.Record(Conditions, claim => claims.GetValueOrDefault(claim, []));
        Assert.Equal(admitted, AdmissionEvaluation.Admits(Conditions, recorded));
    }

    [Fact]
    public void Recording_keeps_only_the_named_claims_and_their_matching_values()
    {
        var claims = new Dictionary<string, string[]> { ["department"] = ["engineering", "sales"], ["groups"] = ["staff", "corfedo", "corfedo"], ["email"] = ["a@example.test"] };
        var recorded = AdmissionEvaluation.Record(Conditions, claim => claims.GetValueOrDefault(claim, []));
        Assert.Equal([("department", 2, "engineering"), ("groups", 3, "corfedo")],
            recorded.OrderBy(x => x.Claim, StringComparer.Ordinal).Select(x => (x.Claim, x.Count, string.Join(",", x.Values))));
    }

    [Fact]
    public void A_connection_without_conditions_admits_every_sign_in() =>
        Assert.True(AdmissionEvaluation.Admits([], AdmissionEvaluation.Record([], _ => [])));
}
