using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// A fulfilment provider or a payment can write to an order while an edit or a promotional discount waits for the tax
/// provider. What it wrote is still there afterwards.
/// </summary>
[Collection("Integration Tests")]
public class OrderMetadataTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ValueWrittenWhileTaxIsCalculated_IsKept(bool isEdit)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", false, false, 100m, 50m, fixedDiscount: 10m, delivery: 5m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 1, 1, delivery: 5m));
        await SetAsync(order => order.ExtendedData["Existing"] = "before");
        var hasWritten = false;
        fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (!hasWritten)
                {
                    hasWritten = true;
                    await SetAsync(order =>
                    {
                        order.ExtendedData["Existing"] = "after";
                        order.ExtendedData["ProviderReference"] = "3PL-42";
                    });
                }

                return ShippingTaxConfigurationResult.FixedRate(20m);
            });

        if (isEdit)
        {
            var line = invoice.Orders!.SelectMany(o => o.LineItems!).Single(l => l.ProductId == store.ListProduct.Id);
            var edited = await fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = invoice.Id,
                AuthorName = "Staff",
                Request = new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = line.Id, Quantity = 2 }] }
            });
            edited.Success.ShouldBeTrue(edited.ErrorMessage);
        }
        else
        {
            await using var discounts = fixture.CreateDbContext();
            var discounted = await fixture.GetService<IInvoiceService>().ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
            {
                InvoiceId = invoice.Id,
                DiscountId = (await discounts.Discounts.SingleAsync(d => d.Code == MixedTaxBasisStore.FixedCode)).Id,
                AuthorName = "Staff"
            });
            discounted.Success.ShouldBeTrue(string.Join("; ", discounted.Messages.Select(m => m.Message)));
        }

        hasWritten.ShouldBeTrue();
        await using var db = fixture.CreateDbContext();
        var saved = await db.Invoices.AsNoTracking().Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
        saved.Total.ShouldNotBe(invoice.Total);
        var data = saved.Orders!.Single().ExtendedData;
        data["Existing"].UnwrapJsonElement()!.ToString().ShouldBe("after");
        data["ProviderReference"].UnwrapJsonElement()!.ToString().ShouldBe("3PL-42");

        async Task SetAsync(Action<Order> change)
        {
            await using var writer = fixture.CreateDbContext();
            var order = await writer.Orders.SingleAsync(o => o.InvoiceId == invoice.Id);
            change(order);
            writer.Entry(order).Property(o => o.ExtendedData).IsModified = true;
            await writer.SaveChangesAsync();
        }
    }
}
