using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Tests.Search.Query;

// A text node reaches the engine as TextNode with its text as written, within 16,384 UTF-8 bytes.
[Trait("Category", "Unit")]
public sealed class TextNodeMappingTests
{
    [Fact]
    public void A_text_node_maps_to_the_engine_text_node()
    {
        var text = CodeQueryMapping.Map(new CodeText { Text = "how is retry's backoff() configured" });
        Assert.Equal((SearchAst.NodeOneofCase.Text, "how is retry's backoff() configured"), (text.NodeCase, text.Text.Text));
        var tree = CodeQueryMapping.Map(CodeQueryParser.Parse("lang:go retry NOT backoff OR jitter").Query);
        Assert.Equal("go", tree.AndNode.Children[0].Filter.Language);
        var any = tree.AndNode.Children[1].OrNode;
        Assert.Equal("retry", any.Children[0].AndNode.Children[0].Text.Text);
        Assert.Equal("backoff", any.Children[0].AndNode.Children[1].NotNode.Inner.Text.Text);
        Assert.Equal("jitter", any.Children[1].Text.Text);
    }

    [Fact]
    public void A_directory_joins_the_text_node()
    {
        var tree = CodeQueryMapping.Map(CodeQueryParser.Parse("retry backoff").Query, new RepositoryDirectoryScope { RepositoryId = 1, Prefix = "src/net" });
        Assert.Equal("retry backoff", tree.AndNode.Children[0].Text.Text);
        Assert.Equal("^src/net/", tree.AndNode.Children[1].Filter.PathRegex);
    }

    [Fact]
    public void Text_nodes_are_bounded_and_negations_anchored()
    {
        Assert.Equal(8192, CodeQueryMapping.Map(new CodeText { Text = new string('é', 8192) }).Text.Text.Length);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new CodeText { Text = new string('é', 8193) })).Code);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new CodeText { Text = "" })).Code);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(CodeQueryParser.Parse("NOT retry").Query)).Code);
    }
}
