using System.Text.Json;
using Corfedo.Client.Transport;
using MessagePack;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Tests.Search.Query;

[Trait("Category", "Unit")]
public sealed class SearchCodeOptionsTests
{
    // Omitted page/snippet/file inputs use the published bounded defaults; a deployment's lower caps always win, including a zero-snippet policy.
    [Fact]
    public void Effective_options_use_defaults_and_clamp_every_client_limit()
    {
        var defaults = SearchFlow.EffectiveOptions(new(), new());
        Assert.Equal(20U, defaults.PageSize); Assert.Equal(512U, defaults.SnippetBytes); Assert.Equal(32U * 1024 * 1024, defaults.MaxFileBytes);
        var lower = SearchFlow.EffectiveOptions(new() { PageSize = 1000, SnippetBytes = 16384, MaximumFileBytes = 32 * 1024 * 1024 },
            new() { MaximumPageSize = 3, MaximumSnippetBytes = 0, MaximumFileBytes = 100 });
        Assert.Equal(3U, lower.PageSize); Assert.Equal(0U, lower.SnippetBytes); Assert.Equal(100U, lower.MaxFileBytes);
    }

    // Client values outside the published engine ceilings fail before execution rather than wrapping unsigned values or creating an unlimited request.
    [Theory]
    [InlineData(0, null, null)] [InlineData(1001, null, null)] [InlineData(null, -1, null)]
    [InlineData(null, 16385, null)] [InlineData(null, null, 0)] [InlineData(null, null, 33554433)]
    public void Invalid_client_options_are_rejected(int? page, int? snippet, int? file) =>
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => SearchFlow.EffectiveOptions(
            new() { PageSize = page, SnippetBytes = snippet, MaximumFileBytes = file }, new())).Code);

    // Startup refuses deployment caps outside the same engine limits, while lower limits remain valid configuration.
    [Theory]
    [InlineData(0, 512, 100)] [InlineData(1001, 512, 100)] [InlineData(20, -1, 100)]
    [InlineData(20, 16385, 100)] [InlineData(20, 512, 0)] [InlineData(20, 512, 33554433)]
    public void Invalid_server_options_fail_validation(int page, int snippet, int file) =>
        Assert.Throws<InvalidOperationException>(() => new ReadExecutionOptions { MaximumPageSize = page, MaximumSnippetBytes = snippet, MaximumFileBytes = file }.Validate());

    // Internal gRPC preserves wrapper presence, every selector variant, contexts, directory and optional scalar values; omitted and explicit-empty includes never collapse together.
    [Theory]
    [InlineData("omitted")] [InlineData("empty")] [InlineData("selected")]
    public void Request_mapping_preserves_typed_scope_and_presence(string variant)
    {
        var request = new SearchCodeRequest { Query = "case:yes needle", Continuation = "opaque",
            Options = new() { PageSize = 1, SnippetBytes = 0, MaximumFileBytes = 3, DeadlineMilliseconds = 4, MaximumWorkUnits = 5 },
            Scope = variant switch
            {
                "empty" => new() { Repositories = [], ContextIds = [] },
                "selected" => new() { Repositories = [new RepositoryIdSelector { RepositoryId = long.MaxValue },
                    new RepositoryNameSelector { Name = "owner/name", Provider = "GitHub", ForgeOrigin = "https://forge.example" },
                    new RepositoryGlobSelector { Pattern = "owner/*" }, new RepositoryRegexSelector { Pattern = "^github\\.com/" }], ContextIds = [Guid.NewGuid()],
                    ExcludedRepositories = [new RepositoryIdSelector { RepositoryId = 2 }], Directory = new() { RepositoryId = 1, Prefix = "src" } },
                _ => null
            } };
        var wire = MessagePackSerializer.Serialize(request, WireSerializer.Options, TestContext.Current.CancellationToken);
        Assert.Equal(JsonSerializer.Serialize(request), JsonSerializer.Serialize(MessagePackSerializer.Deserialize<SearchCodeRequest>(wire, WireSerializer.Options, TestContext.Current.CancellationToken)));
    }
}
