using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.DraftOrders.Extensions;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Draft orders in a store where a service such as Avalara works out the tax.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderTaxProviderTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;
    private readonly RecordingTaxProvider _provider = new();

    public DraftOrderTaxProviderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
        _fixture.TaxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(_provider, new TaxProviderSetting { ProviderKey = _provider.Metadata.Alias, IsEnabled = true }, configuration: null));
    }

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData(false, false, "GBP")]
    [InlineData(true, true, "GBP")]
    [InlineData(false, true, "EUR")]
    [InlineData(true, false, "EUR")]
    public async Task TheProviderDecidesTheTax_AndTheOrderIsReportedToIt(bool pricesIncludeTax, bool shippingIncludesTax, string currency)
    {
        await _provider.SetAsync(8.25m, 4m);

        var draft = await _store.CreateQuoteAsync(pricesIncludeTax, shippingIncludesTax, currency, "shop rate");

        var quoted = _provider.Calls.ShouldHaveSingleItem();
        quoted.Request.IsEstimate.ShouldBeTrue("a quote is not a sale yet");
        draft.Tax.ShouldBe(quoted.Result.TotalTax);
        draft.LineItems.ShouldAllBe(x => x.TaxRate == 8.25m);

        var invoice = await ConvertAsync(draft);

        (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
        ShouldBeReported(invoice, $"DRAFT-{draft.Id:N}");
        var shippingTax = quoted.Result.ShippingTax;
        Convert.ToDecimal(invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate].UnwrapJsonElement())
            .ShouldBe(Math.Round(shippingTax / (draft.ShippingAmount - (shippingIncludesTax ? shippingTax : 0m)) * 100m, 4));
        TaxNotes(invoice).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, "GBP")]
    [InlineData(true, "EUR")]
    public async Task PaymentLink_ChargesTheQuotedTax_AndTheOrderIsReportedToTheProvider(bool pricesIncludeTax, string currency)
    {
        await _provider.SetAsync(8.25m, 4m);
        var draft = await _store.CreateQuoteAsync(pricesIncludeTax, pricesIncludeTax, currency, "shop rate");

        var basket = await _store.OpenLinkAsync(draft);

        var invoice = await _store.PlaceOrderAsync(basket);

        (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
        ShouldBeReported(invoice, $"CHK-{basket.Id:N}");
        TaxNotes(invoice).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderChangedItsRate_TheQuoteIsKept_AndStaffAreTold(bool byLink)
    {
        await _provider.SetAsync(8.25m, 4m);
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        await _provider.SetAsync(10m, 4m);

        var invoice = byLink ? await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft)) : await ConvertAsync(draft);

        (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
        var note = TaxNotes(invoice).ShouldHaveSingleItem();
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description.ShouldNotBeNull();
        note.Description.ShouldContain(draft.Tax.ToString("0.00"));
        note.Description.ShouldContain(_provider.Calls[^1].Result.TotalTax.ToString("0.00"));
    }

    [Fact]
    public async Task TypedRate_IsKept_AndTheProviderDecidesTheRest()
    {
        await _provider.SetAsync(8.25m, 0m);

        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto =>
        {
            dto.DiscountAmount = 0m;
            (dto.LineItems[0].TaxRate, dto.LineItems[0].IsManualTaxRateOverride) = (3m, true);
        });

        draft.LineItems.OrderBy(x => x.SortOrder).Select(x => x.TaxRate).ShouldBe([3m, 8.25m]);
        draft.Tax.ShouldBe(Math.Round(999.99m * 0.03m, 2) + Math.Round(139.93m * 0.0825m, 2));
        (await ConvertAsync(draft)).Tax.ShouldBe(draft.Tax);
    }

    [Fact]
    public async Task ProviderIsDown_TheBuyerCannotOrder_AndNothingChanges()
    {
        await _provider.SetAsync(8.25m, 4m);
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        await _provider.SetAsync(8.25m, 4m, isDown: true);

        (await _store.TryPlaceOrderAsync(await _store.OpenLinkAsync(draft))).Success.ShouldBeFalse();

        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.CountAsync()).ShouldBe(0);
        (await db.DraftOrders.SingleAsync()).Status.ShouldNotBe(DraftOrderStatus.Completed);
        (await db.ProductWarehouses.SingleAsync()).ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task ProviderIsDownWhileQuoting_TheShopRatesAreUsed_AndStaffAreTold()
    {
        await _provider.SetAsync(8.25m, 4m, isDown: true);

        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");

        draft.LineItems.ShouldAllBe(x => x.TaxRate == 20m);
        var told = draft.GetTaxEstimate().ShouldNotBeNull();
        told.Rates.ShouldBe("Machine 20%, Stand 20%, delivery 20%");
        told.Message.ShouldContain("The tax provider gave no answer");
        told.Message.ShouldContain(told.Rates!);
        await _provider.SetAsync(20m, 20m);
        var invoice = await ConvertAsync(draft);
        (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
        ShouldBeReported(invoice, $"DRAFT-{draft.Id:N}");
    }

    [Fact]
    public async Task ExemptBuyer_IsReportedWithTheirNumber()
    {
        await _provider.SetAsync(8.25m, 4m);
        Guid customerId = default;
        await using (var db = _fixture.CreateDbContext())
        {
            var customer = new Customer { Email = "buyer@example.com", TaxExempt = true, TaxExemptionNumber = "EX-1" };
            db.Customers.Add(customer);
            await db.SaveChangesAsync();
            customerId = customer.Id;
        }

        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "exempt", change: dto => dto.CustomerId = customerId);

        var invoice = await ConvertAsync(draft);

        invoice.Tax.ShouldBe(0m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxExemptionNumber].ToString().ShouldBe("EX-1");
        (_provider.Calls[^1].Request.IsTaxExempt, _provider.Calls[^1].Request.TaxExemptionNumber).ShouldBe((true, "EX-1"));
        ShouldBeReported(invoice, $"DRAFT-{draft.Id:N}");
    }

    private void ShouldBeReported(Invoice invoice, string reference)
    {
        _provider.Calls.Count(x => !x.Request.IsEstimate).ShouldBe(1, "one order is one sale");
        var (request, result) = _provider.Calls[^1];
        (request.IsEstimate, request.ReferenceNumber, request.CurrencyCode).ShouldBe((false, reference, invoice.CurrencyCode));
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias].ToString().ShouldBe(_provider.Metadata.Alias);
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId].ToString().ShouldBe(result.TransactionId);
        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxIsEstimated].UnwrapJsonElement()!.ToString().ShouldBe("False");
    }

    private async Task<Invoice> ConvertAsync(DraftOrder draft)
    {
        var result = await TryConvertAsync(draft);
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(x => x.Message)));
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(x => x.Orders!).ThenInclude(x => x.LineItems).SingleAsync(x => x.Id == result.ResultObject!.Id);
    }

    private Task<CrudResult<Invoice>> TryConvertAsync(DraftOrder draft) =>
        _fixture.GetService<IDraftOrderService>().ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });

    private static List<InvoiceNote> TaxNotes(Invoice invoice) =>
        invoice.Notes.Where(x => x.Description?.Contains("tax provider") == true).ToList();
}
