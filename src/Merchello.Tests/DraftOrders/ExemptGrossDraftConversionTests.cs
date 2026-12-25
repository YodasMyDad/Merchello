using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A quote for a tax exempt buyer has the VAT inside its prices removed. The invoice made from it must keep charging
/// the quoted amount, also after staff edit it.
/// </summary>
[Collection("Integration Tests")]
public class ExemptGrossDraftConversionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDraftOrderService _drafts;

    public ExemptGrossDraftConversionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _drafts = fixture.GetService<IDraftOrderService>();
    }

    [Theory]
    [InlineData("GBP", true, true, 120, 0, 0, 100, 100)]
    [InlineData("GBP", true, true, 120, 12, 0, 110, 100)]
    [InlineData("GBP", true, true, 120, 12, 24, 90, 80)]
    [InlineData("JPY", true, true, 1255, 0, 0, 1046, 1046)]
    [InlineData("KWD", true, true, 1.255, 0, 0, 1.046, 1.046)]
    [InlineData("GBP", false, true, 100, 0, 0, 100, 100)]  // net prices: nothing to remove
    [InlineData("GBP", true, false, 120, 12, 0, 132, 120)] // taxable buyer pays the gross price
    [InlineData("GBP", false, false, 100, 10, 0, 132, 100)]
    public async Task ConvertedInvoice_KeepsTheQuotedTotal_AfterAnEdit(
        string currency,
        bool isGross,
        bool isExempt,
        decimal unitPrice,
        decimal shipping,
        decimal discount,
        decimal expectedTotal,
        decimal expectedAdjustedSubTotal)
    {
        await WithSettingsAsync(currency, isGross, async () =>
        {
            var draft = await CreateDraftAsync(currency, isExempt, unitPrice, shipping, discount);
            draft.Total.ShouldBe(expectedTotal);

            var converted = await _drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });
            converted.Success.ShouldBeTrue(string.Join("; ", converted.Messages.Select(m => m.Message)));
            var invoice = await LoadAsync(converted.ResultObject!.Id);
            invoice.Total.ShouldBe(expectedTotal);
            invoice.AdjustedSubTotal.ShouldBe(expectedAdjustedSubTotal);

            await AddFreeItemAsync(invoice.Id);
            var edited = await LoadAsync(invoice.Id);
            edited.Total.ShouldBe(expectedTotal);
            edited.Tax.ShouldBe(invoice.Tax);
            edited.AdjustedSubTotal.ShouldBe(expectedAdjustedSubTotal);
            edited.Orders!.Sum(o => o.ShippingCost).ShouldBe(invoice.Orders!.Sum(o => o.ShippingCost));
        });
    }

    [Fact]
    public async Task ChangedStoreSettings_NeverChangeTheQuotedTotal()
    {
        await WithSettingsAsync("GBP", true, async () =>
        {
            var draft = await CreateDraftAsync("GBP", isExempt: true, unitPrice: 120m, shipping: 12m, discount: 0m);
            _fixture.GetService<IOptions<MerchelloSettings>>().Value.PricesIncludeTax = false;

            var converted = await _drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });

            converted.Success.ShouldBeTrue(string.Join("; ", converted.Messages.Select(m => m.Message)));
            (await LoadAsync(converted.ResultObject!.Id)).Total.ShouldBe(110m);
        });
    }

    private async Task WithSettingsAsync(string currency, bool isGross, Func<Task> test)
    {
        var settings = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var previous = (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry);
        try
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) =
                (currency, isGross, isGross, "GB", "GB");
            await test();
        }
        finally
        {
            (settings.StoreCurrencyCode, settings.PricesIncludeTax, settings.ShippingPricesIncludeTax, settings.HomeTaxCountryCode, settings.DefaultShippingCountry) = previous;
        }
    }

    private async Task<DraftOrder> CreateDraftAsync(string currency, bool isExempt, decimal unitPrice, decimal shipping, decimal discount)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var delivery = builder.CreateShippingOption("Standard", warehouse, fixedCost: shipping);
        var customer = builder.CreateCustomer("exempt@example.com");
        customer.TaxExempt = isExempt;
        var root = builder.CreateProductRoot("Machine", builder.CreateTaxGroup("VAT", 20m));
        var product = builder.CreateProduct("Machine", root, unitPrice);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var created = await _drafts.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = currency,
            TaxExempt = isExempt,
            BillingAddress = new AddressDto
            {
                Name = "Exempt Buyer",
                AddressOne = "1 High Street",
                TownCity = "London",
                PostalCode = "N1 1AA",
                CountryCode = "GB",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = delivery.Id,
            ShippingAmount = shipping,
            DiscountAmount = discount,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Machine",
                    Quantity = 1,
                    UnitPrice = unitPrice,
                    IsTaxable = true,
                    TaxRate = 20m
                }
            ]
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        return created.ResultObject!;
    }

    private async Task AddFreeItemAsync(Guid invoiceId)
    {
        var result = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoiceId,
            AuthorId = Guid.NewGuid(),
            AuthorName = "Staff",
            Request = new EditInvoiceDto
            {
                EditReason = "Add a free gift",
                CustomItems = [new AddCustomItemDto { Name = "Free gift", Sku = "GIFT", Price = 0m, Quantity = 1 }]
            }
        });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders).SingleAsync(i => i.Id == invoiceId);
    }
}
