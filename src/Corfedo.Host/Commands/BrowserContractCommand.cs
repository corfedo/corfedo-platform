using Corfedo.Channel.Web.Composition;

namespace Corfedo.Host.Commands;

/// <summary><c>describe-web-api</c>: the Web API's OpenAPI document, which the web client's generated API code is built from.</summary>
internal static class BrowserContractCommand
{
    public static Task WriteAsync(string output, CancellationToken cancellationToken) =>
        ChannelDescription.WriteAsync<WebChannel>("web-api", output, cancellationToken);
}
