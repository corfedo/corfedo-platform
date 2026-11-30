using Corfedo.Contracts.Integrations;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Unit")]
public sealed class BrowserIntegrationMappingTests
{
    [Fact]
    public void Question_health_enums_map_by_name_and_number()
    {
        // The Web API converts these by value, so each browser member must keep the contract member's name and value.
        Assert.Equal(Enum.GetValues<IntegrationReplyReason>().Select(x => (x.ToString(), (int)x)),
            Enum.GetValues<BrowserIntegrationReplyReason>().Select(x => (x.ToString(), (int)x)));
        Assert.Equal(Enum.GetValues<IntegrationQuestionReason>().Select(x => (x.ToString(), (int)x)),
            Enum.GetValues<BrowserIntegrationQuestionReason>().Select(x => (x.ToString(), (int)x)));
        Assert.Equal(Enum.GetValues<IntegrationQuestionStatus>().Select(x => (x.ToString(), (int)x)),
            Enum.GetValues<BrowserIntegrationQuestionStatus>().Select(x => (x.ToString(), (int)x)));
    }
}
