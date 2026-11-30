using Corfedo.Contracts.Access;
using Corfedo.Data.Entities.Audit;
using Corfedo.Runtime.Audit;

namespace Corfedo.Runtime.Tests.Audit;

public sealed class AuditCatalogueTests
{
    [Fact]
    public void Every_registered_action_declares_a_kind() =>
        Assert.All(AuditActions.All, x => Assert.True(Enum.IsDefined(x.Kind), $"{x.Name} declares no kind."));

    // The audit listing maps stored kinds to the contract's enums by offset: sources and object kinds start at 1, reference roles at 2 (after Subject).
    [Fact]
    public void Stored_kinds_and_their_listing_enums_have_the_same_members()
    {
        Assert.Equal(Enum.GetNames<AuditSourceKind>(), Enum.GetValues<AuditEventSource>().Select(x => ((AuditSourceKind)((int)x + 1)).ToString()));
        Assert.Equal(Enum.GetNames<AuditObjectKind>(), Enum.GetValues<AuditObjectType>().Select(x => ((AuditObjectKind)((int)x + 1)).ToString()));
        Assert.Equal(Enum.GetNames<AuditReferenceRole>().Skip(1), Enum.GetValues<AuditObjectRole>().Select(x => ((AuditReferenceRole)((int)x + 2)).ToString()));
    }
}
