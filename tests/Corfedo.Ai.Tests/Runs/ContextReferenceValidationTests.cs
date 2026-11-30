using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;

namespace Corfedo.Ai.Tests.Runs;

[Trait("Category", "Unit")]
public sealed class ContextReferenceValidationTests
{
    private static readonly Guid Message = Guid.NewGuid(), Run = Guid.NewGuid();

    public static TheoryData<string, AiContextReference> Valid => new()
    {
        { "repository", new() { Kind = AiContextReferenceKind.Repository, RepositoryId = 1, Label = "main" } },
        { "source", new() { Kind = AiContextReferenceKind.Source, RepositoryId = 1, Revision = "abcdef0", Path = "a.cs", StartLine = 2, EndLine = 4, Label = "a.cs:2–4" } },
        { "quote of an answer", new() { Kind = AiContextReferenceKind.Quote, Text = "Retries\nthree times", RunId = Run, Label = "Retries three times" } },
        { "quote of a message", new() { Kind = AiContextReferenceKind.Quote, Text = "Where?", MessageId = Message, Label = "Where?" } },
        { "diagram node", new() { Kind = AiContextReferenceKind.DiagramNode, Title = "Indexing", RunId = Run, Label = "Claim" } },
        { "search", new() { Kind = AiContextReferenceKind.Search, Text = "repo:main retry", CaseSensitive = false, Label = "retry" } },
        { "finding", new() { Kind = AiContextReferenceKind.Finding, RepositoryId = 1, FindingId = 9, Label = "GHSA-1 · lodash" } },
        { "advisory", new() { Kind = AiContextReferenceKind.Advisory, AdvisoryId = "GHSA-abcd-efgh-ijkl", Label = "GHSA-abcd-efgh-ijkl" } },
        { "package", new() { Kind = AiContextReferenceKind.Package, Ecosystem = DependencyEcosystem.Npm, PackageName = "lodash", Label = "lodash" } },
        { "package version", new() { Kind = AiContextReferenceKind.Package, Ecosystem = DependencyEcosystem.Npm, PackageName = "lodash", Version = "4.17.21", Label = "lodash 4.17.21" } },
    };

    public static TheoryData<string, AiContextReference> Invalid => new()
    {
        { "source without a repository", new() { Kind = AiContextReferenceKind.Source, Revision = "abcdef0", Path = "a.cs", Label = "a.cs" } },
        { "quote with a repository", new() { Kind = AiContextReferenceKind.Quote, Text = "x", RunId = Run, RepositoryId = 1, Label = "x" } },
        { "quote without a source", new() { Kind = AiContextReferenceKind.Quote, Text = "x", Label = "x" } },
        { "quote from a message and a run", new() { Kind = AiContextReferenceKind.Quote, Text = "x", MessageId = Message, RunId = Run, Label = "x" } },
        { "quote over its bound", new() { Kind = AiContextReferenceKind.Quote, Text = new string('x', AiContextReference.MaximumQuoteLength + 1), RunId = Run, Label = "x" } },
        { "quote with a control character", new() { Kind = AiContextReferenceKind.Quote, Text = "a\u0007b", RunId = Run, Label = "x" } },
        { "diagram node without a title", new() { Kind = AiContextReferenceKind.DiagramNode, RunId = Run, Label = "Claim" } },
        { "search without case sensitivity", new() { Kind = AiContextReferenceKind.Search, Text = "retry", Label = "retry" } },
        { "blank search", new() { Kind = AiContextReferenceKind.Search, Text = " ", CaseSensitive = false, Label = "retry" } },
        { "finding without an ID", new() { Kind = AiContextReferenceKind.Finding, RepositoryId = 1, Label = "x" } },
        { "advisory with a space", new() { Kind = AiContextReferenceKind.Advisory, AdvisoryId = "GHSA 1", Label = "x" } },
        { "package without a name", new() { Kind = AiContextReferenceKind.Package, Ecosystem = DependencyEcosystem.Npm, Label = "x" } },
        { "version of an advisory", new() { Kind = AiContextReferenceKind.Advisory, AdvisoryId = "GHSA-1", Version = "1", Label = "x" } },
        { "undefined ecosystem", new() { Kind = AiContextReferenceKind.Package, Ecosystem = (DependencyEcosystem)99, PackageName = "a", Label = "x" } },
        { "empty label", new() { Kind = AiContextReferenceKind.Advisory, AdvisoryId = "GHSA-1", Label = "" } },
    };

    [Theory]
    [MemberData(nameof(Valid))]
    public void Each_kind_accepts_its_identity_fields(string _, AiContextReference reference) => reference.Validate();

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Missing_or_foreign_fields_are_rejected(string _, AiContextReference reference) =>
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(reference.Validate).Code);
}
