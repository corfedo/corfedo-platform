using System.Text.Json;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Api.Tests.Endpoints;

[Trait("Category", "Unit")]
public sealed class ApiFailureMappingTests
{
    [Theory]
    [InlineData(FailureCode.InvalidArgument, 400, "invalid_argument")]
    [InlineData(FailureCode.AmbiguousRepository, 400, "ambiguous_repository")]
    [InlineData(FailureCode.Unauthenticated, 401, "unauthenticated")]
    [InlineData(FailureCode.PermissionDenied, 403, "permission_denied")]
    [InlineData(FailureCode.NetworkNotAllowed, 403, "network_not_allowed")]
    [InlineData(FailureCode.FailedPrecondition, 409, "failed_precondition")]
    [InlineData(FailureCode.NotFound, 404, "not_found")]
    [InlineData(FailureCode.RepositoryNotFound, 404, "repository_not_found")]
    [InlineData(FailureCode.ConversationDeleted, 404, "not_found")]
    [InlineData(FailureCode.Conflict, 409, "conflict")]
    [InlineData(FailureCode.RevisionChanged, 409, "revision_changed")]
    [InlineData(FailureCode.AlreadyExists, 409, "already_exists")]
    [InlineData(FailureCode.ContinuationExpired, 410, "continuation_expired")]
    [InlineData(FailureCode.ResourceExhausted, 429, "resource_exhausted")]
    [InlineData(FailureCode.Unavailable, 503, "unavailable")]
    [InlineData(FailureCode.DeadlineExceeded, 504, "deadline_exceeded")]
    [InlineData(FailureCode.Internal, 500, "internal")]
    public async Task Every_failure_code_has_its_public_status_and_code(FailureCode code, int status, string name)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        await ApiErrors.Failure(http, code, candidates: ["github.com/a/x"]).ExecuteAsync(http);
        http.Response.Body.Position = 0;
        var failure = JsonSerializer.Deserialize<ApiFailure>(http.Response.Body, ApiJson.Options)!;
        Assert.Equal((status, name), (http.Response.StatusCode, failure.Code));
        var retry = code is FailureCode.ResourceExhausted or FailureCode.Unavailable ? 1 : (int?)null;
        Assert.Equal(retry, failure.RetryAfterSeconds);
        Assert.Equal(retry?.ToString(System.Globalization.CultureInfo.InvariantCulture), http.Response.Headers.RetryAfter.FirstOrDefault());
        Assert.Equal(code is FailureCode.AmbiguousRepository or FailureCode.RepositoryNotFound ? ["github.com/a/x"] : null, failure.Candidates);
    }
}
