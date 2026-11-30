using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Paging;

namespace Corfedo.Runtime.Tests.Paging;

public sealed class KeysetPositionTests
{
    [Fact]
    public void A_position_reads_back_from_its_cursor_with_its_key_or_without_one()
    {
        var id = Guid.NewGuid();
        var named = new KeysetPosition<Guid> { Key = "line one\nline two", Id = id }.Write("members", "query\nwith newline");
        Assert.Equal(new KeysetPosition<Guid> { Key = "line one\nline two", Id = id }, KeysetPosition<Guid>.Read(named, "members", "query\nwith newline"));
        var unnamed = new KeysetPosition<long> { Key = null, Id = 42 }.Write("repositories", "");
        Assert.Equal(new KeysetPosition<long> { Key = null, Id = 42 }, KeysetPosition<long>.Read(unnamed, "repositories", ""));
        Assert.Null(KeysetPosition<long>.Read(null, "repositories", ""));
    }

    [Fact]
    public void A_cursor_continues_only_its_own_listing_and_scope()
    {
        var cursor = new KeysetPosition<long> { Key = "a", Id = 7 }.Write("repositories", "code:abc");
        Invalid(() => KeysetPosition<long>.Read(cursor, "members", "code:abc"));
        Invalid(() => KeysetPosition<long>.Read(cursor, "repositories", "code:ab"));
        Invalid(() => KeysetPosition<Guid>.Read(cursor, "repositories", "code:abc"));
        Invalid(() => KeysetPosition<long>.Read("not a cursor", "repositories", "code:abc"));
    }

    [Fact]
    public void A_cursor_with_a_non_canonical_ID_or_a_key_in_the_unkeyed_tail_is_rejected()
    {
        var scope = System.Buffers.Text.Base64Url.EncodeToString("s"u8);
        Invalid(() => KeysetPosition<long>.Read(PageCursor.Encode("repositories", scope, "+7", "1", "a"), "repositories", "s"));
        Invalid(() => KeysetPosition<long>.Read(PageCursor.Encode("repositories", scope, "7", "0", "a"), "repositories", "s"));
        Invalid(() => KeysetPosition<long>.Read(PageCursor.Encode("repositories", scope, "7", "2", "a"), "repositories", "s"));
        Assert.Equal(7, KeysetPosition<long>.Read(PageCursor.Encode("repositories", scope, "7", "1", "a"), "repositories", "s")!.Id);
    }

    [Fact]
    public void A_containing_pattern_escapes_the_wildcards_and_the_escape_character() =>
        Assert.Equal(@"%a\%b\_c\\d%", LikePattern.Containing(@"a%b_c\d"));

    private static void Invalid(Action read) => Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(read).Code);
}
