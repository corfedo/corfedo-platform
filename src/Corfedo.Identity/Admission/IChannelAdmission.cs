using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Identity.Admission;

/// <summary>
/// Admits a request for one channel and credential pair of a <see cref="ChannelAdmission"/> label: authenticates the credential and returns the
/// authority the handler invokes with. Registered as a keyed service under <see cref="ChannelAdmissions.Key"/>.
/// </summary>
internal interface IChannelAdmission
{
    /// <summary>
    /// The admitted authority. Throws an <see cref="OperationFailure"/> when the request is not admitted; <see cref="FailureCode.Unauthenticated"/>
    /// challenges, and every other code answers with its HTTP status.
    /// </summary>
    Task<InvocationAuthority> AdmitAsync(HttpContext context, InvocationChannel channel);
}

internal static class ChannelAdmissions
{
    /// <summary>The service key of the admission for a channel and credential pair.</summary>
    public static object Key(InvocationChannel channel, ChannelCredential credential) => (channel, credential);

    public static InvocationProvenance Provenance(Guid credential, RequestOrigin request, InvocationChannel channel, InvocationChannel origin) => new()
    {
        Channel = channel, Origin = origin, CredentialReference = credential, CorrelationId = request.CorrelationId,
        UserAgent = request.UserAgent, NetworkAddress = request.NetworkAddress?.ToString()
    };
}
