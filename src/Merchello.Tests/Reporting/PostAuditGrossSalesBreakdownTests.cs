using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// Post-audit regression tests for the gross-pricing branch of ReportingService.GetSalesBreakdownAsync:
/// - M-02: shipping is only treated as tax-inclusive when the invoice snapshot, Market override or owning
///   store says so (never by default), and embedded-VAT rounding follows the reporting currency.
/// - M-03: VAT stripped for tax-exempt buyers / re-based for cross-border sales (AdjustedSubTotal) is
///   removed from GrossSales and TotalSales.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditGrossSalesBreakdownTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public PostAuditGrossSalesBreakdownTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task M02_GrossProductsNetShipping_DefaultStore_DoesNotCarveVatOutOfNetShipping()
    {
        // 1 x £120.00 gross at 20% (net £100, VAT £20) + £10.00 NET shipping with £2.00 tax on top.
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;
        var invoice = CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 120m, discount: 0m, tax: 22m, total: 132m, shippingCost: 10m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;
        await builder.SaveChangesAsync();

        var breakdown = await CreateReportingService("GBP").GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));

        breakdown.GrossSales.ShouldBe(100.00m);
        breakdown.ShippingCharges.ShouldBe(10.00m);
        breakdown.Taxes.ShouldBe(22.00m);
        breakdown.TotalSales.ShouldBe(132.00m);
    }

    [Fact]
    public async Task M02_ShippingIncludesTax_FromLockedSnapshotOrMarketOverride_StillCarvesVatOutOfShipping()
    {
        // £120.00 gross products + £12.00 GROSS shipping, both at 20%: VAT 20 + 2, Total 132.
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;

        var snapshotInvoice = CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 120m, discount: 0m, tax: 22m, total: 132m, shippingCost: 12m);
        snapshotInvoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;
        snapshotInvoice.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax] = true;

        var marketOverrideInvoice = CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 120m, discount: 0m, tax: 22m, total: 132m, shippingCost: 12m);
        marketOverrideInvoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;
        marketOverrideInvoice.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = true;

        // The locked snapshot wins over a (stale) Market override: £10.00 NET shipping + £2.00 tax on top.
        var snapshotNetInvoice = CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 120m, discount: 0m, tax: 22m, total: 132m, shippingCost: 10m);
        snapshotNetInvoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;
        snapshotNetInvoice.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax] = false;
        snapshotNetInvoice.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = true;
        await builder.SaveChangesAsync();

        var breakdown = await CreateReportingService("GBP").GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));

        breakdown.GrossSales.ShouldBe(300.00m);
        breakdown.ShippingCharges.ShouldBe(30.00m);
        breakdown.Taxes.ShouldBe(66.00m);
        breakdown.TotalSales.ShouldBe(396.00m);
    }

    [Fact]
    public async Task M02_NoSnapshotOrOverride_FallsBackToTheOwningStoresShippingPricesIncludeTax()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Gross Shipping Store",
            StoreKey = "gross-shipping-store",
            StoreCurrencyCode = "USD"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                (await db.MerchelloStores.FindAsync(storeA.Id))!.ShippingPricesIncludeTax = false;
                (await db.MerchelloStores.FindAsync(storeB.Id))!.ShippingPricesIncludeTax = true;
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;

        // Store A (net shipping): $120 gross products + $10 net shipping + $2 shipping tax.
        var netShippingInvoice = CreateGrossInvoice(builder, now, "USD", subTotal: 120m, adjustedSubTotal: 120m, discount: 0m, tax: 22m, total: 132m, shippingCost: 10m);
        netShippingInvoice.StoreId = storeA.Id;
        netShippingInvoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;

        // Store B (gross shipping): $120 gross products + $12 gross shipping.
        var grossShippingInvoice = CreateGrossInvoice(builder, now, "USD", subTotal: 120m, adjustedSubTotal: 120m, discount: 0m, tax: 22m, total: 132m, shippingCost: 12m);
        grossShippingInvoice.StoreId = storeB.Id;
        grossShippingInvoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;
        await builder.SaveChangesAsync();

        var reportingService = CreateReportingService("USD", storeContext);

        SalesBreakdownDto breakdown;
        using (storeContext.BeginAllStoresScope())
        {
            breakdown = await reportingService.GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));
        }

        breakdown.GrossSales.ShouldBe(200.00m);
        breakdown.ShippingCharges.ShouldBe(20.00m);
        breakdown.Taxes.ShouldBe(44.00m);
        breakdown.TotalSales.ShouldBe(264.00m);
    }

    [Fact]
    public async Task M02_JpyReport_RoundsEmbeddedShippingVatToWholeYen()
    {
        // ¥11,000 gross products at 10% (VAT ¥1,000) + ¥500 gross shipping at 10%:
        // embedded shipping VAT = 500 - 500 / 1.1 = 45.4545... -> ¥45 (never ¥45.45).
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;
        var invoice = CreateGrossInvoice(builder, now, "JPY", subTotal: 11000m, adjustedSubTotal: 11000m, discount: 0m, tax: 1045m, total: 11500m, shippingCost: 500m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 10m;
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax] = true;
        await builder.SaveChangesAsync();

        var breakdown = await CreateReportingService("JPY").GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));

        breakdown.ShippingCharges.ShouldBe(455m);
        breakdown.GrossSales.ShouldBe(10000m);
        breakdown.Taxes.ShouldBe(1045m);
        breakdown.TotalSales.ShouldBe(11500m);
    }

    [Fact]
    public async Task M03_TaxExemptGrossInvoice_ReportsVatStrippedSales()
    {
        // Exempt buyer, £120 gross at 20%: home VAT stripped -> AdjustedSubTotal 100, Tax 0, Total 100.
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;
        var invoice = CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 100m, discount: 0m, tax: 0m, total: 100m, shippingCost: 0m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        await builder.SaveChangesAsync();

        var breakdown = await CreateReportingService("GBP").GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));

        breakdown.GrossSales.ShouldBe(100.00m);
        breakdown.Discounts.ShouldBe(0m);
        breakdown.Taxes.ShouldBe(0m);
        breakdown.TotalSales.ShouldBe(100.00m);
    }

    [Fact]
    public async Task M03_TaxExemptGrossInvoice_WithFreeShippingDiscount_KeepsShippingDiscountOutOfProductReconciliation()
    {
        // Exempt buyer, £120 gross at 20% -> £100; zero-rated £12 shipping fully waived by a free-shipping discount.
        // Invoice: SubTotal 120, Discount 12 (shipping only), AdjustedSubTotal 100, Tax 0, Total 100.
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;
        var invoice = CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 100m, discount: 12m, tax: 0m, total: 100m, shippingCost: 12m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        var freeShipping = builder.CreateLineItem(
            invoice.Orders!.Single(),
            name: "Free shipping",
            quantity: 1,
            amount: -12m,
            isTaxable: false,
            taxRate: 0m,
            lineItemType: LineItemType.Discount);
        freeShipping.ExtendedData[Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping);
        await builder.SaveChangesAsync();

        var breakdown = await CreateReportingService("GBP").GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));

        breakdown.GrossSales.ShouldBe(100.00m);
        breakdown.Discounts.ShouldBe(12.00m);
        breakdown.NetSales.ShouldBe(88.00m);
        breakdown.ShippingCharges.ShouldBe(12.00m);
        breakdown.Taxes.ShouldBe(0m);
        breakdown.TotalSales.ShouldBe(100.00m);
    }

    [Fact]
    public async Task M03_CrossBorderRebasedGrossInvoice_ReportsDestinationVatOnly()
    {
        // £120 gross at home 20% re-based to destination 19%: net 100 + VAT 19 -> AdjustedSubTotal 119, Total 119.
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;
        CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 119m, discount: 0m, tax: 19m, total: 119m, shippingCost: 0m);
        await builder.SaveChangesAsync();

        var breakdown = await CreateReportingService("GBP").GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));

        breakdown.GrossSales.ShouldBe(100.00m);
        breakdown.Taxes.ShouldBe(19.00m);
        breakdown.TotalSales.ShouldBe(119.00m);
    }

    [Fact]
    public async Task M03_OrdinaryGrossInvoices_AreUnchanged()
    {
        var builder = _fixture.CreateDataBuilder();
        var now = DateTime.UtcNow;

        // £120 gross at 20%, no discount: net 100, VAT 20, Total 120.
        CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 120m, discount: 0m, tax: 20m, total: 120m, shippingCost: 0m);

        // £120 gross with a £24 gross product discount: AdjustedSubTotal 96 (net 80, VAT 16), Total 96.
        CreateGrossInvoice(builder, now, "GBP", subTotal: 120m, adjustedSubTotal: 96m, discount: 24m, tax: 16m, total: 96m, shippingCost: 0m);
        await builder.SaveChangesAsync();

        var breakdown = await CreateReportingService("GBP").GetSalesBreakdownAsync(now.AddDays(-1), now.AddDays(1));

        breakdown.GrossSales.ShouldBe(200.00m);
        breakdown.Discounts.ShouldBe(20.00m);
        breakdown.NetSales.ShouldBe(180.00m);
        breakdown.Taxes.ShouldBe(36.00m);
        breakdown.TotalSales.ShouldBe(216.00m);
    }

    private ReportingService CreateReportingService(string reportingCurrencyCode, IStoreContext? storeContext = null) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = reportingCurrencyCode }),
            storeSettingsService: null,
            storeContext: storeContext);

    private static Invoice CreateGrossInvoice(
        TestDataBuilder builder,
        DateTime createdUtc,
        string currencyCode,
        decimal subTotal,
        decimal adjustedSubTotal,
        decimal discount,
        decimal tax,
        decimal total,
        decimal shippingCost)
    {
        var invoice = builder.CreateInvoice(customerEmail: $"buyer-{Guid.NewGuid():N}@test.com", total: total);
        invoice.DateCreated = createdUtc;
        invoice.CurrencyCode = currencyCode;
        invoice.StoreCurrencyCode = currencyCode;
        invoice.PricesIncludeTax = true;
        invoice.SubTotal = subTotal;
        invoice.Discount = discount;
        invoice.AdjustedSubTotal = adjustedSubTotal;
        invoice.Tax = tax;
        invoice.Total = total;

        var order = builder.CreateOrder(invoice: invoice, status: OrderStatus.Completed);
        order.ShippingCost = shippingCost;
        builder.CreateLineItem(order, name: "Gross item", quantity: 1, amount: subTotal, cost: 0m);
        return invoice;
    }
}
