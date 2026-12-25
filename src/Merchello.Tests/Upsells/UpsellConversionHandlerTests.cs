using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Upsells;

/// <summary>
/// A rule earns what it sold: the one unit it added itself, or all units of an offer the shopper took.
/// </summary>
public class UpsellConversionHandlerTests
{
    private readonly Guid _ruleId = Guid.NewGuid();
    private readonly Guid _productId = Guid.NewGuid();
    private readonly Invoice _invoice = new() { Id = Guid.NewGuid(), Orders = [] };

    [Fact]
    public async Task AutoAddedLine_CreditsOneUnitInStoreCurrency()
    {
        var order = AddOrder(CreateLine(quantity: 3, amount: 5m, amountInStoreCurrency: 4m));

        var conversion = (await RecordAsync(order)).ShouldHaveSingleItem();

        conversion.UpsellRuleId.ShouldBe(_ruleId);
        conversion.ProductId.ShouldBe(_productId);
        conversion.Amount.ShouldBe(4m);
    }

    [Fact]
    public async Task AutoAddedLineSplitOverTwoWarehouses_CreditsOneUnitOnce()
    {
        var first = AddOrder(CreateLine(quantity: 1, amount: 5m));
        var second = AddOrder(CreateLine(quantity: 2, amount: 5m));

        var conversions = (await RecordAsync(first)).Concat(await RecordAsync(second));

        conversions.ShouldHaveSingleItem().Amount.ShouldBe(5m);
    }

    [Fact]
    public async Task OfferTheShopperTook_CreditsAllUnits()
    {
        _invoice.ExtendedData[Constants.ExtendedDataKeys.UpsellImpressions] =
            $$"""[{"UpsellRuleId":"{{_ruleId}}","ProductIds":["{{_productId}}"],"DisplayLocation":1,"Timestamp":"2026-01-01T00:00:00Z"}]""";
        var order = AddOrder(CreateLine(quantity: 3, amount: 5m, isAutoAdded: false));

        (await RecordAsync(order)).ShouldHaveSingleItem().Amount.ShouldBe(15m);
    }

    internal static async Task<List<RecordUpsellConversionParameters>> RecordAsync(Order order)
    {
        var recorded = new List<RecordUpsellConversionParameters>();
        var analytics = new Mock<IUpsellAnalyticsService>();
        analytics.Setup(x => x.RecordConversionAsync(It.IsAny<RecordUpsellConversionParameters>(), It.IsAny<CancellationToken>()))
            .Callback<RecordUpsellConversionParameters, CancellationToken>((p, _) => recorded.Add(p))
            .Returns(Task.CompletedTask);
        await new UpsellConversionHandler(analytics.Object, NullLogger<UpsellConversionHandler>.Instance)
            .HandleAsync(new OrderCreatedNotification(order), CancellationToken.None);
        return recorded;
    }

    private Order AddOrder(LineItem lineItem)
    {
        var order = new Order { Id = Guid.NewGuid(), InvoiceId = _invoice.Id, Invoice = _invoice, LineItems = [lineItem] };
        _invoice.Orders!.Add(order);
        return order;
    }

    private LineItem CreateLine(int quantity, decimal amount, decimal? amountInStoreCurrency = null, bool isAutoAdded = true)
    {
        var lineItem = new LineItem
        {
            Id = Guid.NewGuid(),
            ProductId = _productId,
            LineItemType = LineItemType.Product,
            Quantity = quantity,
            Amount = amount,
            AmountInStoreCurrency = amountInStoreCurrency
        };
        if (isAutoAdded)
            lineItem.ExtendedData[Constants.ExtendedDataKeys.AutoAddedByUpsellRule] = _ruleId.ToString();
        return lineItem;
    }
}
