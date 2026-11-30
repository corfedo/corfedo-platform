using Corfedo.Contracts.Search;
using Corfedo.Tools.Records;
using Corfedo.Tools.Tests.Records;

namespace Corfedo.Tools.Tests.Search;

/// <summary>find_usages: the request, declarations on the first page, uses grouped by repository and the marks of declaring repositories.</summary>
[Trait("Category", "Unit")]
public sealed class UsagesToolTests
{
    private const string Revision = "0123456789abcdef0123456789abcdef01234567";
    private static readonly CodeSourceRevision Api = new() { Repository = "example.test/acme/api", RepositoryId = 7, Revision = Revision };
    private static readonly CodeSourceRevision Web = new() { Repository = "example.test/acme/web", RepositoryId = 8, Revision = Revision };

    private static CodeFileSearchResult Use(CodeSourceRevision source, string path, int line, string content) => new()
    {
        Source = source, Path = path, Language = "csharp",
        ContentMatch = new() { Chunks = [new() { Bytes = new() { Start = 0, End = 1 }, Lines = new() { Start = (uint)line, End = (uint)line }, Content = content,
            Highlights = [new() { Start = 0, End = 1 }] }] }
    };

    // The first page names the declarations and how many repositories declare the name; uses follow by repository, a repository that
    // declares the name marked. Items are the declarations, then the files with uses.
    [Fact]
    public async Task The_first_page_lists_declarations_then_uses_with_declaring_repositories_marked()
    {
        var gateway = new FakeGateway().On<FindCodeUsagesRequest, FindCodeUsagesResponse>(_ => new()
        {
            Page = new() { Status = CodeSearchStatus.Complete, Results = [Use(Api, "src/run.cs", 4, "Charge();\n"), Use(Web, "app/pay.cs", 9, "Charge(x);\n")] },
            Declarations = [new() { Source = Api, Status = CodeReadStatus.Found, Path = "src/pay.cs", Snippet = "void Charge()\n",
                Symbol = new() { Id = 1, Name = "Charge", Kind = CodeSymbolKind.Method, Bytes = new() { Start = 0, End = 6 }, Lines = new() { Start = 3, End = 5 } } }],
            DeclaringRepositories = 1, DeclaringRepositoriesExact = true, DeclaringPageRepositories = [7], DeclaringPageRepositoriesExact = true
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_usages",
            """{"name":"Charge","repositories":["acme/*"],"scope":"depends_on:nuget/Stripe.net","language":"csharp","path":"^src/"}"""));
        var request = gateway.Last<FindCodeUsagesRequest>();
        Assert.Equal(("Charge", "depends_on:nuget/Stripe.net", "csharp", "^src/", 10), (request.Name, request.ScopeQuery, request.Language, request.PathRegex, request.Options.PageSize));
        Assert.Equal("acme/*", Assert.IsType<RepositoryGlobSelector>(Assert.Single(request.Scope!.Repositories!)).Pattern);
        Assert.Equal([("src/pay.cs", 7L), ("src/run.cs", 7L), ("app/pay.cs", 8L)], output.Items.Select(x => (x.Path!, x.RepositoryId!.Value)));
        Assert.Equal("""
            status: complete
            declarations of Charge: 1 repository
            ## example.test/acme/api revision 0123456789ab
            [c1] src/pay.cs (method Charge)
            3	void Charge()
            uses of Charge, files in repository order:
            ## example.test/acme/api revision 0123456789ab (declares its own Charge)
            [c2] src/run.cs
            4:	Charge();
            ## example.test/acme/web revision 0123456789ab
            [c3] app/pay.cs
            9:	Charge(x);

            """.Replace("\r\n", "\n"), output.Render(["c1", "c2", "c3"]));
        var record = Assert.IsType<FindUsagesResult>(output.Record(["r0", "r1", "r2"]));
        Assert.Equal((1, true, true), (record.DeclaringRepositories, record.DeclaringRepositoriesExact, record.DeclaredInExact));
        Assert.Equal(["example.test/acme/api"], record.DeclaredIn);
        Assert.Equal(["r0"], record.Declarations.Select(x => x.Ref));
        Assert.Equal(["r1", "r2"], record.Hits.Select(x => x.Ref));
        Assert.Contains("\"declaredIn\": [", ScriptJson.Of(output));
    }

    // A continuation page has no declarations; marks from a lookup that did not cover the page say other repositories may declare the name.
    [Fact]
    public async Task A_continuation_page_has_only_uses_and_says_when_marks_may_be_incomplete()
    {
        var gateway = new FakeGateway().On<FindCodeUsagesRequest, FindCodeUsagesResponse>(_ => new()
        {
            Page = new() { Status = CodeSearchStatus.Complete, Results = [Use(Web, "app/pay.cs", 9, "Charge(x);\n")], Continuation = "more" }
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_usages", """{"name":"Charge","limit":1,"continuation":"next"}"""));
        Assert.Equal(("next", 1), (gateway.Last<FindCodeUsagesRequest>().Continuation, gateway.Last<FindCodeUsagesRequest>().Options.PageSize));
        Assert.Equal("""
            status: complete
            uses of Charge, files in repository order:
            ## example.test/acme/web revision 0123456789ab
            app/pay.cs
            9:	Charge(x);
            unmarked repositories may also declare their own Charge
            continuation: more

            """.Replace("\r\n", "\n"), output.Render(null));
        var record = Assert.IsType<FindUsagesResult>(output.Record(["r0"]));
        Assert.Equal((null, false, "more"), (record.DeclaringRepositories, record.DeclaredInExact, record.Continuation));
    }
}
