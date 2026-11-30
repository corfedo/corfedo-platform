using Corfedo.Contracts.Execution;

namespace Corfedo.Contracts.Identity;

/// <summary>
/// The admission of a long-lived request of a public client credential, such as a stream or the wait of a non-streaming AI request: an
/// authority valid until the credential expires and at most the maximum stream lifetime, and the check the channel repeats at the stream
/// revalidation cadence that the credential's client connection is still current.
/// </summary>
public sealed record ClientStreamAdmission
{
    public required InvocationAuthority Authority { get; init; }
    public required Func<CancellationToken, Task<bool>> CurrentAsync { get; init; }
}
