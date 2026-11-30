using System.Net;
using System.Net.Sockets;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Providers.ChatCompletions;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;
using Corfedo.Ai.Providers.Catalog;

namespace Corfedo.Ai.Tests.Providers.Connectivity;

[Trait("Category", "Integration")]
public sealed class ProviderHttpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // localhost is a host name, so only the resolved loopback address shows the endpoint is local.
    [Fact]
    public async Task Strict_egress_blocks_a_host_name_resolving_to_loopback_as_a_deterministic_provider_failure()
    {
        using var listener = Listen();
        using var http = new ProviderHttp(new ProviderEgress());
        var model = new ChatCompletionsModel(http.Client(Key), AiProviderKind.OpenAiCompatible, $"https://localhost:{Port(listener)}/v1",
            ChatCompletionsDialect.None, "m", new() { ContextWindow = 128_000, MaximumOutputTokens = 8192 });
        var failure = await Assert.ThrowsAsync<AgentModelException>(() =>
            model.StreamAsync([new(ChatRole.User, "hi")], new(), _ => ValueTask.CompletedTask, Ct));
        Assert.Equal(("provider_endpoint_blocked", false), (failure.Category, failure.Transient));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Https_only_egress_blocks_http_before_connecting()
    {
        using var listener = Listen();
        using var http = new ProviderHttp(new ProviderEgress { Mode = ProviderEgressMode.AllowPrivateNetwork });
        using var client = http.Client(Key);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://localhost:{Port(listener)}/", Ct));
        Assert.IsType<ProviderEndpointBlockedException>(error.InnerException);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Insecure_egress_connects_to_a_local_endpoint()
    {
        using var listener = Listen();
        var served = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync(Ct);
            var buffer = new byte[4096];
            await socket.ReceiveAsync(buffer, Ct);
            await socket.SendAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), Ct);
        }, Ct);
        using var http = new ProviderHttp(new ProviderEgress { Mode = ProviderEgressMode.Insecure });
        using var client = http.Client(Key);
        using var response = await client.GetAsync($"http://localhost:{Port(listener)}/", Ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await served;
    }

    private static readonly IProviderAuthenticator Key =
        ProviderAuthentication.ForModelList(new OpenAiCompatibleProviderSettings { BaseUrl = "http://localhost/" }, new() { Id = Guid.NewGuid(), Credential = new AiProviderApiKey { Key = "sk" } },
            new EntraTokens(new ProviderHttp(new HttpClientHandler()), new ProviderEgress()), new GoogleTokens(new ProviderHttp(new HttpClientHandler()), new ProviderEgress()),
            TimeProvider.System);

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
}
