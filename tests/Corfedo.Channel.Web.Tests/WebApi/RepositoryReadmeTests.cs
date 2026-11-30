using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;

namespace Corfedo.Channel.Web.Tests.WebApi;

// The README read lists the published build's root and reads the README there, with the code browser's tree and file operations.
[Trait("Category", "Unit")]
public sealed class RepositoryReadmeTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    // The reads pass the caller's authority through unchanged; the fake gateway does not inspect it.
    private static readonly InvocationAuthority Authority = null!;

    private static CodeTreeEntry File(string path) => new() { Path = path, Directory = false };
    private static CodeTreeEntry Directory(string path) => new() { Path = path, Directory = true };

    [Fact]
    public void A_Markdown_README_in_the_root_comes_before_other_README_files()
    {
        Assert.Equal("README.md", RepositoryReadme.Of([File("readme.txt"), File("README.md"), Directory("src")])?.Path);
        Assert.Equal("README", RepositoryReadme.Of([File("README"), Directory("README.md")])?.Path);
        Assert.Equal("readme.rst", RepositoryReadme.Of([File("readme.rst"), File("README.txt")])?.Path);
        Assert.Null(RepositoryReadme.Of([File("READMEFIRST.md"), File("README.md.orig"), Directory("docs")]));
    }

    [Fact]
    public async Task The_README_is_read_at_the_published_commit_after_every_page_of_the_root()
    {
        var gateway = new Gateway(
            [Tree([File("a.txt"), File("readme.txt")], continuation: "next"), Tree([File("README.md"), Directory("src")])],
            request => new() { Status = CodeReadStatus.Found, Repository = "github.com/acme/api", Path = request.File.Path, Revision = Commit,
                Content = Encoding.UTF8.GetBytes("# Api"), FileSizeBytes = 5, LineCount = 1, Truncated = true, RepositoryId = 7 });
        var readme = await RepositoryReadme.ReadAsync(gateway, Authority, 7, Commit, CancellationToken.None);
        Assert.Equal((BrowserReadmeStatus.Found, Commit), (readme.Status, readme.Revision));
        Assert.Equal(("README.md", BrowserCodeReadStatus.Found, "# Api", true), (readme.File!.Path, readme.File.Status, Encoding.UTF8.GetString(readme.File.Content),
            readme.File.Truncated));
        Assert.Equal([(null, CodeReadLimits.MaximumPageSize), ("next", CodeReadLimits.MaximumPageSize)], gateway.Trees.Select(x => (x.Continuation, x.PageSize)));
        Assert.All(gateway.Trees, x => Assert.Equal((7L, Commit, ""), (x.Repository.RepositoryId, x.Repository.Revision, x.Directory)));
        var read = Assert.Single(gateway.Files);
        Assert.Equal((7L, "README.md", Commit), (read.File.RepositoryId, read.File.Path, read.File.Revision));
    }

    [Fact]
    public async Task Each_state_without_a_README_to_show_is_distinct()
    {
        var unpublished = new Gateway([]);
        Assert.Equal((BrowserReadmeStatus.NotPublished, null), Result(await RepositoryReadme.ReadAsync(unpublished, Authority, 7, null, CancellationToken.None)));
        Assert.Empty(unpublished.Trees);

        Assert.Equal((BrowserReadmeStatus.NotFound, Commit), Result(await Read(new Gateway([Tree([File("READMEFIRST.md"), Directory("docs")])]))));
        foreach (var status in new[] { CodeReadStatus.Stale, CodeReadStatus.Unavailable })
            Assert.Equal((BrowserReadmeStatus.Unreadable, Commit), Result(await Read(new Gateway([Tree([], status: status)]))));
        // A listing that stopped early is not proof that the root has no README.
        var partial = Tree([File("a.txt")]) with { Execution = new() { WorkUnits = 1, ArtifactsExamined = 1, RetainedResults = 1,
            PartialReasons = [SearchPartialReason.Deadline] } };
        Assert.Equal((BrowserReadmeStatus.Unreadable, Commit), Result(await Read(new Gateway([partial]))));
        foreach (var status in new[] { CodeReadStatus.Stale, CodeReadStatus.Unavailable, CodeReadStatus.NotFound })
        {
            var readme = await Read(new Gateway([Tree([File("README.md")])], request => new() { Status = status, Repository = "github.com/acme/api",
                Path = request.File.Path, RepositoryId = 7 }));
            Assert.Equal((BrowserReadmeStatus.Unreadable, Commit, null), (readme.Status, readme.Revision, readme.File));
        }
    }

    [Fact]
    public async Task A_caller_without_code_read_gets_the_code_reads_failure()
    {
        var gateway = new Gateway([], denied: true);
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => Read(gateway));
        Assert.Equal(FailureCode.PermissionDenied, failure.Code);
    }

    private static Task<BrowserRepositoryReadme> Read(Gateway gateway) => RepositoryReadme.ReadAsync(gateway, Authority, 7, Commit, CancellationToken.None);
    private static (BrowserReadmeStatus, string?) Result(BrowserRepositoryReadme readme) => (readme.Status, readme.Revision);

    private static ListCodeTreeResponse Tree(IReadOnlyList<CodeTreeEntry> entries, string? continuation = null, CodeReadStatus status = CodeReadStatus.Found) =>
        new() { Status = status, Repository = "github.com/acme/api", Revision = status == CodeReadStatus.Found ? Commit : null, Entries = entries,
            Continuation = continuation, RepositoryId = 7 };

    // Answers tree pages in order and file reads with `file`; with `denied` every read fails as the operations do without code read.
    private sealed class Gateway(IReadOnlyList<ListCodeTreeResponse> pages, Func<ReadCodeFileRequest, ReadCodeFileResponse>? file = null, bool denied = false)
        : IGateway
    {
        public List<ListCodeTreeRequest> Trees { get; } = [];
        public List<ReadCodeFileRequest> Files { get; } = [];

        public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
        {
            if (denied) throw new OperationFailure(FailureCode.PermissionDenied, "Current repository access is required.");
            switch (operation)
            {
                case ListCodeTreeRequest tree: Trees.Add(tree); return ValueTask.FromResult((T)(object)pages[Trees.Count - 1]);
                case ReadCodeFileRequest read: Files.Add(read); return ValueTask.FromResult((T)(object)file!(read));
                default: throw new InvalidOperationException(operation.GetType().Name);
            }
        }

        public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
