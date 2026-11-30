using Corfedo.Contracts.Access;
using Corfedo.Data.Entities.Audit;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Unit")]
public sealed class BrowserAuditMappingTests
{
    [Fact]
    public void Every_stored_audit_object_kind_has_a_matching_gateway_and_browser_type()
    {
        var kinds = Enum.GetValues<AuditObjectKind>();
        Assert.Equal(kinds.Length, Enum.GetValues<AuditObjectType>().Length);
        Assert.Equal(kinds.Length, Enum.GetValues<BrowserAuditObjectType>().Length);
        foreach (var kind in kinds)
        {
            var type = (AuditObjectType)((int)kind - 1);
            Assert.Equal(kind.ToString(), type.ToString());
            Assert.Equal(kind.ToString(), BrowserSearchMapping.As<BrowserAuditObjectType>(type).ToString());
        }
    }
}
