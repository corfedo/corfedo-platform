using Corfedo.Data.Entities.Identity;

namespace Corfedo.Identity.Admission;

/// <summary>
/// Workspace admission conditions over the claims a session recorded at sign-in. Every condition must hold: <c>Equals</c> needs exactly one
/// value equal to the condition value, <c>Contains</c> any value equal to it.
/// </summary>
public static class AdmissionEvaluation
{
    /// <summary>For each claim the conditions name, the number of values the token carried and those equal to a condition value.</summary>
    public static List<SessionAdmissionClaim> Record(IEnumerable<SignInAdmissionCondition> conditions, Func<string, IReadOnlyList<string>> values) =>
        conditions.GroupBy(x => x.Claim, StringComparer.Ordinal).Select(claim =>
        {
            var carried = values(claim.Key);
            var expected = claim.Select(x => x.Value).ToHashSet(StringComparer.Ordinal);
            return new SessionAdmissionClaim
            {
                Claim = claim.Key, Count = carried.Count, Values = carried.Where(expected.Contains).Distinct(StringComparer.Ordinal).ToArray()
            };
        }).ToList();

    public static bool Admits(IEnumerable<SignInAdmissionCondition> conditions, IReadOnlyCollection<SessionAdmissionClaim> claims) =>
        conditions.All(condition => claims.SingleOrDefault(x => x.Claim == condition.Claim) is { } claim && condition.Kind switch
        {
            SignInConditionKind.Equals => claim.Count == 1 && claim.Values.Contains(condition.Value, StringComparer.Ordinal),
            SignInConditionKind.Contains => claim.Values.Contains(condition.Value, StringComparer.Ordinal),
            _ => false
        });
}
