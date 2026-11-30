using Corfedo.Contracts.Execution;

namespace Corfedo.Contracts.Identity;

/// <summary>Authentication scheme names and challenge items of stored sign-in connections.</summary>
public static class SignInSchemes
{
    /// <summary>Authentication property item holding the JSON <see cref="SessionReference"/> of the session that started a test sign-in.</summary>
    public const string TesterProperty = "corfedo:tester";
    /// <summary>Authentication property item holding the setup session that started a test or verification sign-in.</summary>
    public const string SetupProperty = "corfedo:setup";
    /// <summary>Authentication property item holding the revision a test or verification sign-in signs in through.</summary>
    public const string TestRevisionProperty = "corfedo:test-revision";
    /// <summary>Authentication property item holding the SCIM directory whose identity mapping a verification sign-in by a browser session proves.</summary>
    public const string ProofProperty = "corfedo:scim-proof";
    /// <summary>
    /// Authentication property item holding the flow that started a sign-in: <see cref="InvocationChannel.Browser"/> for Web,
    /// <see cref="InvocationChannel.Issuer"/> for the issuer's authorization page. The issuer completes every sign-in and records the flow as
    /// the invocation origin; a sign-in without a flow fails.
    /// </summary>
    public const string FlowProperty = "corfedo:flow";

    /// <summary>The <see cref="FlowProperty"/> value of a flow that starts sign-ins.</summary>
    public static string Flow(InvocationChannel flow) => flow is InvocationChannel.Browser or InvocationChannel.Issuer ? flow.ToString()
        : throw new ArgumentOutOfRangeException(nameof(flow), "Only Web and the issuer start sign-ins.");

    /// <summary>The flow a <see cref="FlowProperty"/> value names, or null for a missing or unknown value.</summary>
    public static InvocationChannel? ParseFlow(string? value) => value switch
    {
        nameof(InvocationChannel.Browser) => InvocationChannel.Browser, nameof(InvocationChannel.Issuer) => InvocationChannel.Issuer, _ => null
    };

    /// <summary>The scheme that signs in through a connection's working revision.</summary>
    public static string Working(Guid connection) => "oidc:" + connection.ToString("N");
    /// <summary>The scheme that test-signs in through a connection's candidate revision.</summary>
    public static string Test(Guid connection) => "oidc-test:" + connection.ToString("N");
    /// <summary>
    /// The scheme that verifies an identity through a connection's working revision, for recovery or a SCIM directory's proof; it creates no session.
    /// </summary>
    public static string Verify(Guid connection) => "oidc-verify:" + connection.ToString("N");
    /// <summary>The one redirect URI path a connection registers at its provider, shared by sign-in and test sign-in.</summary>
    public static string CallbackPath(Guid connection) => IssuerPaths.CallbackPrefix + "/" + connection.ToString("N");
}

/// <summary>
/// The verified outcome of a test sign-in through a candidate revision, or of a verification sign-in through the working revision for
/// recovery or a directory proof. Exactly one of <see cref="Tester"/> and <see cref="SetupSessionId"/> names who started it.
/// </summary>
public sealed record SignInTestResult
{
    public required Guid ConnectionId { get; init; }
    public required long Revision { get; init; }
    public required Guid TenantId { get; init; }
    /// <summary>The browser session that started a test from Settings › Sign-in.</summary>
    public SessionReference? Tester { get; init; }
    /// <summary>The setup or recovery session that started the test or verification.</summary>
    public Guid? SetupSessionId { get; init; }
    /// <summary>A verification sign-in through the working revision rather than a test of the candidate.</summary>
    public bool Verification { get; init; }
    /// <summary>The SCIM directory a browser session's verification sign-in proves.</summary>
    public Guid? ScimDirectoryId { get; init; }
    public required string Subject { get; init; }
    public string? Email { get; init; }
    public string? DisplayName { get; init; }
    /// <summary>Whether the token satisfied the tested revision's admission conditions.</summary>
    public required bool Admitted { get; init; }
    /// <summary>The groups-claim values the token carried, when the tested revision has a groups claim and they could be read.</summary>
    public IReadOnlyList<string>? GroupValues { get; init; }
    public Access.AccessGroupsError? GroupsError { get; init; }
}

/// <summary>Records a test sign-in for whoever started it; the issuer records it through the Gateway with the flow as the origin.</summary>
public interface ISignInTestRecorder
{
    Task RecordAsync(SignInTestResult result, RequestOrigin origin, InvocationChannel flow, CancellationToken cancellationToken);
}
