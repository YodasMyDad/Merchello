using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// An invoice without VAT, with one parcel by a carrier whose rates include tax and one by the store's own delivery.
/// Calculating it again without a change must not change it.
/// </summary>
[Collection("Integration Tests")]
public sealed class TaxInclusiveCarrierRecalculationTests : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private readonly ServiceTestFixture _fixture;
    private string? _homeCountryBefore;

    public TaxInclusiveCarrierRecalculationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    public async Task InitializeAsync()
    {
        var settings = (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        _homeCountryBefore = settings.HomeTaxCountryCode;
        settings.HomeTaxCountryCode = "GB";
    }

    public async Task DisposeAsync() =>
        (await _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello.HomeTaxCountryCode = _homeCountryBefore;

    [Theory]
    [InlineData(12, 12, true)]
    [InlineData(5, 45, true)]
    [InlineData(100, 20, true)]
    [InlineData(12, 12, false)]
    public async Task RecalculateInvoiceTotals_NothingChanged_KeepsTheTotal(int flat, int carrier, bool carrierRatesIncludeTax)
    {
        var invoiceId = await CreateInvoiceAsync(flat, carrier, carrierRatesIncludeTax);
        var invoice = await _fixture.DbContext.Invoices
            .Include(i => i.Orders!).ThenInclude(o => o.LineItems)
            .SingleAsync(i => i.Id == invoiceId);
        var service = (InvoiceService)_fixture.GetService<IInvoiceService>();

        List<decimal> totals = [];
        for (var i = 0; i < 4; i++)
        {
            (await service.RecalculateInvoiceTotalsAsync(invoice, invoice.Orders!.ToList(), default)).ShouldBeNull();
            totals.Add(invoice.Total);
        }

        totals.Distinct().Count().ShouldBe(1, string.Join(" | ", totals));
    }

    [Theory]
    [InlineData(12, 12, true)]
    [InlineData(5, 45, true)]
    [InlineData(100, 20, true)]
    [InlineData(12, 12, false)]
    public async Task EditInvoice_NothingChanged_KeepsTheTotal(int flat, int carrier, bool carrierRatesIncludeTax)
    {
        var invoiceId = await CreateInvoiceAsync(flat, carrier, carrierRatesIncludeTax);

        List<decimal> totals = [];
        for (var i = 0; i < 4; i++)
        {
            var result = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = invoiceId,
                Request = new EditInvoiceDto { EditReason = $"Look again {i}" },
                AuthorName = "Test"
            });
            result.Success.ShouldBeTrue(result.ErrorMessage);
            _fixture.DbContext.ChangeTracker.Clear();
            totals.Add(await _fixture.DbContext.Invoices.Where(x => x.Id == invoiceId).Select(x => x.Total).SingleAsync());
        }

        totals.Distinct().Count().ShouldBe(1, string.Join(" | ", totals));
    }

    private async Task<Guid> CreateInvoiceAsync(decimal flat, decimal carrier, bool carrierRatesIncludeTax)
    {
        var provider = new Mock<IShippingProvider>();
        provider.Setup(x => x.Metadata).Returns(new ShippingProviderMetadata
        {
            Key = "carrier",
            DisplayName = "carrier",
            RatesIncludeTax = carrierRatesIncludeTax
        });
        Mock.Get(_fixture.GetService<IShippingProviderManager>())
            .Setup(x => x.GetProviderAsync("carrier", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredShippingProvider(
                provider.Object, new ShippingProviderConfiguration { ProviderKey = "carrier", IsEnabled = true }));

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("VAT", 20m);
        var product = builder.CreateProduct("P", builder.CreateProductRoot("P", taxGroup), 120m);
        var customer = builder.CreateCustomer("exempt@example.com");
        var invoice = builder.CreateInvoice(customer.Email, 0m, customer);
        invoice.PricesIncludeTax = true;
        invoice.ShippingAddress = new Address { AddressOne = "1", TownCity = "T", PostalCode = "AB1 2CD", CountryCode = "GB" };
        invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        invoice.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = true;

        var ownWarehouse = builder.CreateWarehouse("W1", "GB");
        var ownOrder = builder.CreateOrder(invoice, ownWarehouse, builder.CreateShippingOption("Own", ownWarehouse, fixedCost: flat));
        ownOrder.ShippingCost = flat;
        var carrierWarehouse = builder.CreateWarehouse("W2", "GB");
        var carrierOrder = builder.CreateOrder(
            invoice, carrierWarehouse, builder.CreateShippingOption("Carrier", carrierWarehouse, fixedCost: carrier));
        carrierOrder.ShippingCost = carrier;
        carrierOrder.ShippingOptionId = Guid.Empty;
        carrierOrder.ShippingProviderKey = "carrier";
        foreach (var order in new[] { ownOrder, carrierOrder })
        {
            builder.CreateLineItem(order, product, quantity: 1, amount: 120m, taxRate: 20m).TaxGroupId = taxGroup.Id;
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice.Id;
    }
}
