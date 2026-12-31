using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// One product is on an order twice: the line that a tax-exempt customer bought still has its tax rate, the line that
/// staff added has none. A discount on one of them must not lower the other one in the reports.
/// </summary>
[Collection("Integration Tests")]
public class DiscountOfOneLineReportTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoLinesOfOneSku_NetSalesAreThoseOfTheInvoice(bool isDiscountOnTheAddedLine)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", storePricesIncludeTax: true, listPricesIncludeTax: false, listPrice: 100m, storePrice: 105m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.ExemptBuyer, 5, 1));
        await EditAsync(invoice.Id, new EditInvoiceDto
        {
            EditReason = "Two more",
            ProductsToAdd = [new AddProductToOrderDto { ProductId = store.ListProduct.Id, Quantity = 2, WarehouseId = store.Warehouse.Id, ShippingOptionId = store.Delivery.Id }]
        });
        var lines = (await LoadAsync(invoice.Id)).Orders!.SelectMany(o => o.LineItems!).Where(l => l.ProductId == store.ListProduct.Id).OrderByDescending(l => l.Quantity).ToList();
        lines.Select(l => l.Sku).Distinct().Count().ShouldBe(1);
        lines.Select(l => l.TaxRate).ShouldBe([20m, 0m]);
        var line = isDiscountOnTheAddedLine ? lines[1] : lines[0];
        await EditAsync(invoice.Id, new EditInvoiceDto
        {
            EditReason = "Discount",
            LineItems = [new EditLineItemDto { Id = line.Id, Discount = new LineItemDiscountDto { Type = DiscountValueType.Percentage, Value = 25m, Reason = "Scratched" } }]
        });

        var saved = await LoadAsync(invoice.Id);
        saved.Orders!.SelectMany(o => o.LineItems!).Single(l => l.LineItemType == LineItemType.Discount).GetParentLineItemId().ShouldBe(line.Id);
        saved.Tax.ShouldBe(0m);
        saved.Total.ShouldBe(isDiscountOnTheAddedLine ? 750m : 675m); // 7 of 100 and 1 of 100, less 25% of 2 or of 5
        var (start, end) = (DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        var reports = fixture.GetService<IFinancialReportingService>();
        (await reports.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters { StartDate = start, EndDate = end })).TotalNetSales.ShouldBe(saved.Total);
        var products = await reports.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters { StartDate = start, EndDate = end });
        products.TotalNetRevenue.ShouldBe(saved.Total);
        products.Items.Select(i => i.NetRevenue).OrderDescending().ShouldBe([saved.Total - 100m, 100m]);
    }

    private async Task EditAsync(Guid invoiceId, EditInvoiceDto request)
    {
        var result = await fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(
            new EditInvoiceParameters { InvoiceId = invoiceId, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }
}
