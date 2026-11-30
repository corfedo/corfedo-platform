namespace Corfedo.Contracts.Execution;

/// <summary>
/// The <see cref="FailureCode.Unavailable"/> ends of a remote stream that a reopen resolves at once: the receiver ended it at its workload
/// token's expiry, or the caller ended it because the channel generation it ran on was retired.
/// </summary>
public static class RemoteStreamEnds
{
    public const string TokenExpired = "The workload token expired.";
    public const string ChannelRenewed = "The workload channel was renewed.";

    public static bool ReopensAtOnce(OperationFailure failure) => failure.Code == FailureCode.Unavailable && failure.Message is TokenExpired or ChannelRenewed;
}
