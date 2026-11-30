namespace Corfedo.Contracts.Execution;

/// <summary>The category of an <see cref="OperationFailure"/>. Values are stable and never reused; the default fails closed.</summary>
public enum FailureCode : byte
{
    Internal = 0,
    InvalidArgument = 1,
    NotFound = 2,
    Conflict = 3,
    PermissionDenied = 4,
    Unauthenticated = 5,
    Unavailable = 6,
    DeadlineExceeded = 7,
    ResourceExhausted = 8,
    ContinuationExpired = 9,
    RepositoryNotFound = 10,
    AmbiguousRepository = 11,
    // The request comes from a network the workspace's or the credential's network allowlist excludes.
    NetworkNotAllowed = 12,
    // The installation's configuration does not allow the requested state.
    FailedPrecondition = 13,
    // The object changed after the caller read it: the expected revision the request carries is no longer current.
    RevisionChanged = 14,
    // Another object already holds the name or identifier the request gives.
    AlreadyExists = 15,
    // The conversation was deleted by its owner and is not purged yet. Platform roles act on it; channels show it as not found.
    ConversationDeleted = 16
}

/// <summary>The public name and HTTP status of each failure code, shared by the public API, MCP and the Web API.</summary>
public static class FailureCodes
{
    public static string PublicName(this FailureCode code) => code switch
    {
        FailureCode.InvalidArgument => "invalid_argument",
        FailureCode.NotFound or FailureCode.ConversationDeleted => "not_found",
        FailureCode.Conflict => "conflict",
        FailureCode.PermissionDenied => "permission_denied",
        FailureCode.Unauthenticated => "unauthenticated",
        FailureCode.Unavailable => "unavailable",
        FailureCode.DeadlineExceeded => "deadline_exceeded",
        FailureCode.ResourceExhausted => "resource_exhausted",
        FailureCode.ContinuationExpired => "continuation_expired",
        FailureCode.RepositoryNotFound => "repository_not_found",
        FailureCode.AmbiguousRepository => "ambiguous_repository",
        FailureCode.NetworkNotAllowed => "network_not_allowed",
        FailureCode.FailedPrecondition => "failed_precondition",
        FailureCode.RevisionChanged => "revision_changed",
        FailureCode.AlreadyExists => "already_exists",
        _ => "internal"
    };

    public static int HttpStatus(this FailureCode code) => code switch
    {
        FailureCode.InvalidArgument or FailureCode.AmbiguousRepository => 400,
        FailureCode.Unauthenticated => 401,
        FailureCode.PermissionDenied or FailureCode.NetworkNotAllowed => 403,
        FailureCode.NotFound or FailureCode.RepositoryNotFound or FailureCode.ConversationDeleted => 404,
        FailureCode.Conflict or FailureCode.FailedPrecondition or FailureCode.RevisionChanged or FailureCode.AlreadyExists => 409,
        FailureCode.ContinuationExpired => 410,
        FailureCode.ResourceExhausted => 429,
        FailureCode.Unavailable => 503,
        FailureCode.DeadlineExceeded => 504,
        _ => 500
    };

    /// <summary>The <c>Retry-After</c> delay for transient capacity and availability failures.</summary>
    public static int? RetryAfterSeconds(this FailureCode code) =>
        code is FailureCode.ResourceExhausted or FailureCode.Unavailable ? 1 : null;
}
