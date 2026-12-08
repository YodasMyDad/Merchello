using Merchello.AI.Constants;
using Merchello.AI.KnowledgeSets;
using Shouldly;
using Xunit;

namespace Merchello.Tests.AI;

public class MerchelloKnowledgeSetTests
{
    [Fact]
    public async Task MerchelloKnowledgeSet_ExposesMetadataAndNonEmptyMarkdownItems()
    {
        var knowledgeSet = new MerchelloKnowledgeSet();

        knowledgeSet.Id.ShouldBe(MerchelloAIConstants.KnowledgeSetId);
        knowledgeSet.Name.ShouldBe("Merchello Commerce");
        knowledgeSet.Icon.ShouldBe("icon-shopping-basket");
        knowledgeSet.Description.ShouldNotBeNullOrWhiteSpace();

        var items = await knowledgeSet.GetItemsAsync(CancellationToken.None);

        items.Count.ShouldBe(4);
        items.Select(i => i.Key).ShouldContain("catalog-and-variants");
        items.Select(i => i.Key).ShouldContain("orders-payments-fulfilment");
        items.Select(i => i.Key).ShouldContain("pricing-currency-promotions");
        items.Select(i => i.Key).ShouldContain("setup-datasync-and-mcp-handoff");

        foreach (var item in items)
        {
            item.Name.ShouldNotBeNullOrWhiteSpace();
            item.Description.ShouldNotBeNullOrWhiteSpace();
            var content = await item.GetContentAsync(CancellationToken.None);
            content.ShouldNotBeNullOrWhiteSpace();
        }
    }
}
