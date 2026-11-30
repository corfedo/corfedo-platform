using System.Text;

namespace Corfedo.Features.Access.Scim.Users;

/// <summary>
/// The User attributes a directory stores (RFC 7643 §4.1): what a <c>POST</c> or <c>PUT</c> sends and what a <c>PATCH</c> changes. Other
/// attributes, including the enterprise extension, are accepted by the endpoint and not stored.
/// </summary>
public sealed record ScimUserValues
{
    public const int IdentifierBytes = 512, NameLength = 200, EmailLength = 512, EmailTypeLength = 64, MaximumEmails = 20;

    public required string UserName { get; init; }
    /// <summary>The attribute every preset derives the identity key from; a replaced user keeps its value when a request does not send it.</summary>
    public string? ExternalId { get; init; }
    /// <summary>Null when a request does not send it: a created user is active, a replaced one keeps its value.</summary>
    public bool? Active { get; init; }
    public string? DisplayName { get; init; }
    public string? GivenName { get; init; }
    public string? FamilyName { get; init; }
    public string? Formatted { get; init; }
    public IReadOnlyList<ScimUserEmail> Emails { get; init; } = [];

    /// <summary>The form of a <c>userName</c> that lookups and uniqueness compare: the name lowered with the invariant culture.</summary>
    public static string UserNameKey(string userName) => userName.ToLowerInvariant();

    /// <summary>Why the values cannot be stored; null when they can.</summary>
    public string? Problem()
    {
        if (new[] { UserName, ExternalId, DisplayName, GivenName, FamilyName, Formatted }.Any(ScimValues.HasControl)
            || Emails.Any(x => ScimValues.HasControl(x.Value) || ScimValues.HasControl(x.Type)))
        {
            return "Values cannot contain control characters.";
        }

        if (string.IsNullOrWhiteSpace(UserName) || Encoding.UTF8.GetByteCount(UserName) > IdentifierBytes)
            return $"userName is required and at most {IdentifierBytes} bytes long.";
        if (ExternalId is { } external && (external.Length == 0 || Encoding.UTF8.GetByteCount(external) > IdentifierBytes))
            return $"externalId is at most {IdentifierBytes} bytes long.";
        if (new[] { DisplayName, GivenName, FamilyName, Formatted }.Any(x => x?.Length > NameLength))
            return $"Names are at most {NameLength} characters long.";
        if (Emails.Count > MaximumEmails) return $"A user has at most {MaximumEmails} emails.";
        if (Emails.Any(x => string.IsNullOrWhiteSpace(x.Value) || x.Value.Length > EmailLength || x.Type?.Length > EmailTypeLength))
            return $"An email needs a value of at most {EmailLength} characters and a type of at most {EmailTypeLength}.";
        return null;
    }

    public bool SameAs(ScimUserValues other) =>
        (UserName, ExternalId, Active, DisplayName, GivenName, FamilyName, Formatted)
            == (other.UserName, other.ExternalId, other.Active, other.DisplayName, other.GivenName, other.FamilyName, other.Formatted)
        && Emails.SequenceEqual(other.Emails);
}

public sealed record ScimUserEmail
{
    public required string Value { get; init; }
    public string? Type { get; init; }
    public bool Primary { get; init; }
}

/// <summary>The stored attribute a PATCH operation's path names.</summary>
public enum ScimUserAttribute { UserName, ExternalId, Active, DisplayName, Name, GivenName, FamilyName, Formatted, Emails }

/// <summary>The sub-attribute of the emails a filtered path selects; <see cref="Whole"/> for the emails themselves.</summary>
public enum ScimEmailField { Whole, Value, Type, Primary }

/// <summary>The value filter of an emails path, such as <c>emails[type eq "work"]</c>: one sub-attribute compared for equality.</summary>
public sealed record ScimEmailFilter
{
    public required ScimEmailField Field { get; init; }
    public string? Text { get; init; }
    public bool? Flag { get; init; }

    public bool Matches(ScimUserEmail email) => Field switch
    {
        ScimEmailField.Value => string.Equals(email.Value, Text, StringComparison.OrdinalIgnoreCase),
        ScimEmailField.Type => string.Equals(email.Type, Text, StringComparison.OrdinalIgnoreCase),
        _ => email.Primary == Flag
    };
}

/// <summary>
/// One PATCH operation on a stored attribute, parsed by the endpoint: the value for the attribute's type, <see cref="Text"/> for strings,
/// <see cref="Flag"/> for booleans, the name parts (<see cref="GivenName"/>, <see cref="FamilyName"/>, <see cref="Formatted"/>) for
/// <c>name</c> and <see cref="Emails"/> for emails. An operation without a path is parsed into one operation per attribute it sets.
/// </summary>
public sealed record ScimUserPatch
{
    public required ScimPatchOp Op { get; init; }
    public required ScimUserAttribute Attribute { get; init; }
    public ScimEmailFilter? Filter { get; init; }
    public ScimEmailField Field { get; init; }
    public string? Text { get; init; }
    public bool? Flag { get; init; }
    public string? GivenName { get; init; }
    public string? FamilyName { get; init; }
    public string? Formatted { get; init; }
    public IReadOnlyList<ScimUserEmail>? Emails { get; init; }
}

/// <summary>Applies PATCH operations (RFC 7644 §3.5.2) to stored values.</summary>
public static class ScimUserPatching
{
    /// <summary>The values after <paramref name="operations"/> in order, or why an operation cannot apply.</summary>
    public static (ScimUserValues? Values, string? Problem) Apply(ScimUserValues current, IReadOnlyList<ScimUserPatch> operations)
    {
        var values = current;
        foreach (var operation in operations)
        {
            var remove = operation.Op == ScimPatchOp.Remove;
            switch (operation.Attribute)
            {
                case ScimUserAttribute.UserName:
                    if (remove) return (null, "userName is required and cannot be removed.");
                    values = values with { UserName = operation.Text ?? "" };
                    break;
                case ScimUserAttribute.ExternalId:
                    values = values with { ExternalId = remove ? null : operation.Text };
                    break;
                case ScimUserAttribute.Active:
                    if (remove || operation.Flag is not { } active) return (null, "active needs a boolean value.");
                    values = values with { Active = active };
                    break;
                case ScimUserAttribute.DisplayName:
                    values = values with { DisplayName = remove ? null : operation.Text };
                    break;
                case ScimUserAttribute.GivenName:
                    values = values with { GivenName = remove ? null : operation.Text };
                    break;
                case ScimUserAttribute.FamilyName:
                    values = values with { FamilyName = remove ? null : operation.Text };
                    break;
                case ScimUserAttribute.Formatted:
                    values = values with { Formatted = remove ? null : operation.Text };
                    break;
                case ScimUserAttribute.Name:
                    values = remove ? values with { GivenName = null, FamilyName = null, Formatted = null }
                        : operation.Op == ScimPatchOp.Replace ? values with { GivenName = operation.GivenName, FamilyName = operation.FamilyName, Formatted = operation.Formatted }
                        : values with
                        {
                            GivenName = operation.GivenName ?? values.GivenName, FamilyName = operation.FamilyName ?? values.FamilyName,
                            Formatted = operation.Formatted ?? values.Formatted
                        };
                    break;
                case ScimUserAttribute.Emails:
                    values = values with { Emails = ApplyEmails(values.Emails, operation) };
                    break;
            }
        }

        return (values, null);
    }

    private static IReadOnlyList<ScimUserEmail> ApplyEmails(IReadOnlyList<ScimUserEmail> emails, ScimUserPatch operation)
    {
        List<ScimUserEmail> result;
        if (operation.Filter is not { } filter)
        {
            result = operation.Op switch
            {
                ScimPatchOp.Remove => [],
                ScimPatchOp.Replace => [.. operation.Emails ?? []],
                // Add merges by address: an address already present takes the sent type and primary flag.
                _ => [.. emails.Where(x => !(operation.Emails ?? []).Any(added => string.Equals(added.Value, x.Value, StringComparison.OrdinalIgnoreCase))),
                    .. operation.Emails ?? []]
            };
        }
        else if (operation.Op == ScimPatchOp.Remove)
            result = operation.Field == ScimEmailField.Whole ? [.. emails.Where(x => !filter.Matches(x))]
                : [.. emails.Select(x => filter.Matches(x) ? Clear(x, operation.Field) : x).OfType<ScimUserEmail>()];
        else
        {
            result = [.. emails.Select(x => filter.Matches(x) ? Set(x, operation) : x)];
            // A filter on the type that selects nothing adds an email of that type, as Entra ID sends a new address.
            if (!emails.Any(filter.Matches) && filter.Field == ScimEmailField.Type && Set(new ScimUserEmail { Value = "", Type = filter.Text }, operation) is var added
                && added.Value.Length > 0)
                result.Add(added);
        }
        // At most one address is primary: the last one marked keeps the flag.
        var primary = result.FindLastIndex(x => x.Primary);
        return [.. result.Select((x, index) => x.Primary && index != primary ? x with { Primary = false } : x)];
    }

    private static ScimUserEmail Set(ScimUserEmail email, ScimUserPatch operation) => operation.Field switch
    {
        ScimEmailField.Value => email with { Value = operation.Text ?? "" },
        ScimEmailField.Type => email with { Type = operation.Text },
        ScimEmailField.Primary => email with { Primary = operation.Flag ?? false },
        _ => operation.Emails is [var replacement] ? replacement : email
    };

    // Removing an address's value removes the address; its type or primary flag is cleared.
    private static ScimUserEmail? Clear(ScimUserEmail email, ScimEmailField field) => field switch
    {
        ScimEmailField.Type => email with { Type = null },
        ScimEmailField.Primary => email with { Primary = false },
        _ => null
    };
}
