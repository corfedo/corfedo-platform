using System.Net;
using System.Net.Http.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Testing.Postgres;

namespace Corfedo.Channel.Api.Tests.Fixtures;

public static class PublicApiServer
{
    // The ingress capture counts commands of HTTP requests; credential reloads the change feed starts are background work.
    public static async Task<ApiServer> StartAsync(OAuthWorld world, SearchWorld.CallFixture f, bool remote, DatabaseCommandCapture ingress)
    {
        ingress.ScopeToRequests();
        return await world.StartApiAsync(overrides: builder =>
        {
            builder.ReplaceGateway(PlatformRole.Api, f.Serving.Forge.Gateway(remote, InvocationChannel.Api));
            builder.InterceptProductDatabase(ingress);
        });
    }

    public static async Task<ApiFailure> ErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var failure = (await response.Content.ReadFromJsonAsync<ApiFailure>(ApiJson.Options))!;
        Assert.Equal(code, failure.Code); Assert.True(Guid.TryParse(failure.CorrelationId, out _));
        Assert.Equal(failure.CorrelationId, response.Headers.GetValues("X-Correlation-ID").Single());
        return failure;
    }

}
