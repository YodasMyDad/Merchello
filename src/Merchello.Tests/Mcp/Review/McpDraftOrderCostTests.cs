using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// A proposed draft order takes a missing cost from the product, which has it in store currency. The reviewer, the draft
/// order and the order get it in the currency of the draft order.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpDraftOrderCostTests(MerchelloHttpFixture site)
{
    private const decimal ProductCost = 5m;
    private readonly McpProposalReviewHost _host = new(site);

    [Theory]
    [InlineData(true, 0, 2.5)]
    [InlineData(true, 4, 4)]
    [InlineData(false, 0, 5)]
    public async Task ProductCost_IsListedAndSavedInTheCurrencyOfTheDraftOrder(bool isOtherCurrency, decimal typedCost, decimal expected)
    {
        var proposal = await StageAsync(isOtherCurrency ? await GetOtherCurrencyAsync() : null, typedCost);

        proposal.Preview!.Changes.Single(x => x.Field.EndsWith("Cost", StringComparison.Ordinal)).NewValue.ShouldStartWith(expected.ToString("0.##"));
        proposal.Preview.Warnings.ShouldHaveSingleItem();
        (await _host.ApplyAsync(proposal)).Succeeded.ShouldBeTrue();
        (await GetSavedLineAsync(proposal)).Cost.ShouldBe(expected);
    }

    [Fact]
    public async Task NoExchangeRate_TheReviewerIsTold_AndTheOrderGetsTheCostOfTheProduct()
    {
        var storeCurrency = await GetStoreCurrencyAsync();
        var proposal = await StageAsync("KWD", 0m);

        proposal.Preview!.Warnings.ShouldContain(x => x.Contains("no exchange rate for KWD") && x.Contains($"5 {storeCurrency}"));
        (await _host.ApplyAsync(proposal)).Succeeded.ShouldBeTrue();
        DraftLineFacts.GetStoreCost(await GetSavedLineAsync(proposal)).ShouldBe(ProductCost);
    }

    private async Task<McpProposalDetailDto> StageAsync(string? currency, decimal cost)
    {
        await McpProposalScenarios.SaveExchangeRatesAsync(_host, await GetOtherCurrencyAsync());
        var product = await McpProposalScenarios.NewProductAsync(_host);
        return await _host.StageAsync(McpActionKind.CreateDraftOrder, new
        {
            customerEmail = "a@example.com",
            currencyCode = currency,
            purchaseOrder = Guid.NewGuid().ToString("N"),
            lineItems = new[] { new { productId = product.Id, name = "Lamp", quantity = 2, unitPrice = 40m, cost } }
        });
    }

    private async Task<DraftOrderLineItem> GetSavedLineAsync(McpProposalDetailDto proposal)
    {
        var order = proposal.Preview!.Changes.Single(x => x.Field == "PurchaseOrder").NewValue!;
        return await _host.QueryAsync(db => db.DraftOrders.AsNoTracking().Where(x => x.PurchaseOrder == order).SelectMany(x => x.LineItems).SingleAsync());
    }

    /// <summary>The tests of the setup share this site and can change its currency.</summary>
    private async Task<string> GetOtherCurrencyAsync() => await GetStoreCurrencyAsync() == "GBP" ? "USD" : "GBP";

    private async Task<string> GetStoreCurrencyAsync()
    {
        await using var scope = site.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;
    }
}
