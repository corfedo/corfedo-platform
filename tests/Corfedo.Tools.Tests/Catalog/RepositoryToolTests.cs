using Corfedo.Contracts.Repositories;
using Corfedo.Tools.Tests.Records;

namespace Corfedo.Tools.Tests.Catalog;

/// <summary>list_repositories: the request it sends and the lines it renders.</summary>
[Trait("Category", "Unit")]
public sealed class RepositoryToolTests
{
    private static RepositoryChoice Choice(long id, string name, bool codeReadable, string? indexedRef = null, string? commit = null) => new()
    {
        RepositoryId = id, Name = name, Provider = "GitHub", ForgeHost = "forge.example", CodeReadable = codeReadable, IndexedRef = indexedRef,
        Commit = commit, CommittedAt = commit is null ? null : new DateTimeOffset(2026, 11, 3, 12, 49, 0, TimeSpan.Zero)
    };

    // Every repository the caller can access is listed after the total and this page's positions, so a page holds as many lines as the
    // choices it received; one without code read keeps its ref, revision and commit date and says that its code cannot be read.
    [Fact]
    public async Task Repositories_without_code_read_are_listed_with_their_revision()
    {
        var gateway = new FakeGateway().On<ListRepositoryChoicesRequest, ListRepositoryChoicesResponse>(_ => new()
        {
            Repositories =
            [
                Choice(1, "forge.example/acme/api", true, "HEAD", "0123456789abcdef0123456789abcdef01234567"),
                Choice(2, "forge.example/acme/infra", false, "HEAD", "89abcdef0123456789abcdef0123456789abcdef"),
                Choice(3, "forge.example/acme/legacy", false)
            ],
            NextCursor = "next", Total = 240, Start = 100
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("list_repositories", "{}"));
        Assert.Equal(3, output.ResultCount);
        Assert.Equal("""
            240 repositories, 101-103 on this page
            forge.example/acme/api HEAD revision 0123456789ab committed 2026-11-03T12:49:00Z
            forge.example/acme/infra HEAD revision 89abcdef0123 committed 2026-11-03T12:49:00Z, no code access
            forge.example/acme/legacy not indexed, no code access
            continuation: next

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Equal("""
            {
              "total": 240,
              "start": 100,
              "repositories": [
                {
                  "name": "forge.example/acme/api",
                  "codeReadable": true,
                  "indexedRef": "HEAD",
                  "revision": "0123456789ab",
                  "committed": "2026-11-03T12:49:00+00:00"
                },
                {
                  "name": "forge.example/acme/infra",
                  "codeReadable": false,
                  "indexedRef": "HEAD",
                  "revision": "89abcdef0123",
                  "committed": "2026-11-03T12:49:00+00:00"
                },
                {
                  "name": "forge.example/acme/legacy",
                  "codeReadable": false
                }
              ],
              "continuation": "next"
            }
            """, ScriptJson.Of(output));
    }
}
