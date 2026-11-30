using Corfedo.Channel.Api.Composition;

namespace Corfedo.Host.Commands;

/// <summary><c>describe-api</c>: the public API's OpenAPI document, described for the reserved example workspace.</summary>
internal static class ApiContractCommand
{
    public static Task WriteAsync(string output, CancellationToken cancellationToken) =>
        ChannelDescription.WriteAsync<PublicApiDescription>("api-v1", output, cancellationToken);
}
