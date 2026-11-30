using Corfedo.Contracts.Execution;
using Corfedo.Intelligence.Dependencies;

namespace Corfedo.Intelligence.Tests.Dependencies;

public sealed class ListCursorTests
{
    private static readonly string Pin = ListCursor.Pin(["a", "b", "c"]);

    [Fact]
    public void A_cursor_continues_its_list_at_the_next_row()
    {
        var cursor = ListCursor.Next(DependencyListing.PackageUses, Pin, 2, 3);

        Assert.Equal(2, ListCursor.Position(cursor, DependencyListing.PackageUses, Pin, 3));
        Assert.Null(ListCursor.Next(DependencyListing.PackageUses, Pin, 3, 3));
    }

    [Fact]
    public void A_cursor_of_another_listing_is_an_invalid_argument()
    {
        var cursor = ListCursor.Next(DependencyListing.DependencyTree, Pin, 1, 3);

        var failure = Assert.Throws<OperationFailure>(() => ListCursor.Position(cursor, DependencyListing.PackageUses, Pin, 3));
        Assert.Equal(FailureCode.InvalidArgument, failure.Code);
    }

    [Fact]
    public void A_cursor_of_a_changed_list_is_a_conflict()
    {
        var cursor = ListCursor.Next(DependencyListing.PackageUses, Pin, 1, 3);

        var failure = Assert.Throws<OperationFailure>(() => ListCursor.Position(cursor, DependencyListing.PackageUses, ListCursor.Pin(["a", "c"]), 2));
        Assert.Equal(FailureCode.Conflict, failure.Code);
    }
}
