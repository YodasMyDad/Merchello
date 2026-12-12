using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax;

[Collection("Integration Tests")]
public class AuditBatchDTaxAndShippingRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutDiscountService _checkoutDiscountService;
    private readonly IDiscountService _discountService;
    private readonly IInvoiceService _invoiceService;
    private readonly IInvoiceEditService _invoiceEditService;
    private readonly IDraftOrderService _draftOrderService;
    private readonly ITaxService _taxService;
    private readonly ILineItemService _lineItemService;

    public AuditBatchDTaxAndShippingRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutDiscountService = fixture.GetService<ICheckoutDiscountService>();
        _discountService = fixture.GetService<IDiscountService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _invoiceEditService = fixture.GetService<IInvoiceEditService>();
        _draftOrderService = fixture.GetService<IDraftOrderService>();
        _taxService = fixture.GetService<ITaxService>();
        _lineItemService = fixture.GetService<ILineItemService>();
    }

    [Fact]
    public async Task BUG06_CrossBorderDynamicVat_RepeatedRecalculationAndDiscountApplication_NeverCompoundsShipping()
    {
        // Home DE (19% VAT), Destination AT (20% VAT), raw gross shipping €11.90 -> adjusted €12.00.
        // Recalculating 3 times in a row, applying a discount code, and passing echoed adjusted shipping
        // override must ALWAYS yield €12.00 (never €12.10 or €12.20).
        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = "EUR";
                s.PricesIncludeTax = true;
                s.ShippingPricesIncludeTax = true;
                s.EnableCrossBorderDynamicVat = true;
                s.HomeTaxCountryCode = "DE";
                s.DefaultShippingCountry = "DE";
            },
            async () =>
            {
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("DE", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(19m));
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("AT", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("EU Standard VAT", 19m);
                var warehouse = dataBuilder.CreateWarehouse("Berlin WH", "DE");
                dataBuilder.AddServiceRegion(warehouse, "DE");
                dataBuilder.AddServiceRegion(warehouse, "AT");
                var shippingOption = dataBuilder.CreateShippingOption("EU Standard", warehouse, fixedCost: 11.90m);
                SetupFlatRateQuote(shippingOption, "EUR");

                var productRoot = dataBuilder.CreateProductRoot("Alpine Jacket", taxGroup);
                var product = dataBuilder.CreateProduct("Alpine Jacket - M", productRoot, price: 119.00m);
                product.Sku = "SKU-BUG06-DE-AT";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 20);

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                (await _taxService.CreateTaxGroupRate(taxGroup.Id, "DE", null, 19m)).Success.ShouldBeTrue();
                (await _taxService.CreateTaxGroupRate(taxGroup.Id, "AT", null, 20m)).Success.ShouldBeTrue();

                var discountCreate = await _discountService.CreateAsync(new CreateDiscountParameters
                {
                    Name = "Save 10%",
                    Category = DiscountCategory.AmountOffOrder,
                    Method = DiscountMethod.Code,
                    Code = "SAVE10AT",
                    ValueType = DiscountValueType.Percentage,
                    Value = 10m,
                    StartsAt = DateTime.UtcNow.AddMinutes(-5),
                    CanCombineWithProductDiscounts = true,
                    CanCombineWithOrderDiscounts = true,
                    CanCombineWithShippingDiscounts = true
                });
                discountCreate.Success.ShouldBeTrue();

                var basket = _checkoutService.CreateBasket("EUR");
                basket.ShippingAddress = dataBuilder.CreateTestAddress("buyer@example.at", "AT", "Anna", "Austria");
                basket.LineItems.Add(_checkoutService.CreateLineItem(product, 1));

                // Recalculate 3 consecutive times with no override
                for (var i = 0; i < 3; i++)
                {
                    await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                    {
                        Basket = basket,
                        CountryCode = "AT"
                    });

                    basket.Shipping.ShouldBe(12.00m);
                    basket.AdjustedSubTotal.ShouldBe(120.00m);
                    basket.Tax.ShouldBe(22.00m);
                    basket.Total.ShouldBe(132.00m);
                }

                // Persist basket before applying discount code to also cover ProtectedExtendedDataJson round-trip
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

                // Apply discount code (triggers multiple CalculateBasketAsync passes inside CheckoutDiscountService)
                var applyDiscount = await _checkoutDiscountService.ApplyDiscountCodeAsync(basket, "SAVE10AT", "AT");
                applyDiscount.Success.ShouldBeTrue();
                basket = applyDiscount.ResultObject.ShouldNotBeNull();
                basket.Shipping.ShouldBe(12.00m);

                // Recalculate again after discount application
                await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = "AT"
                });
                basket.Shipping.ShouldBe(12.00m);

                // Simulate explicit checkout shipping selection + echoed adjusted override (e.g. payment method switch)
                await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = "AT",
                    ShippingAmountOverride = 11.90m,
                    TaxableShippingAmountOverride = 11.90m
                });
                basket.Shipping.ShouldBe(12.00m);

                await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = "AT",
                    ShippingAmountOverride = basket.Shipping // echoed 12.00m without TaxableShippingAmountOverride
                });
                basket.Shipping.ShouldBe(12.00m);
            });
    }

    [Fact]
    public async Task BUG06_QuantityTierShipping_CartQuantityCrossingTier_UpdatesBasketShippingInsteadOfStaleQuote()
    {
        // Quantity tiers: 1-2 items = £5.00, 3+ items = £9.00.
        // Adding items across the tier boundary must update basket.Shipping from £5 -> £9 (and back to £5 on reduction).
        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = "GBP";
                s.PricesIncludeTax = false;
                s.ShippingPricesIncludeTax = false;
                s.DefaultShippingCountry = "GB";
            },
            async () =>
            {
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("Zero VAT", 0m);
                var warehouse = dataBuilder.CreateWarehouse("UK Tier WH", "GB");
                dataBuilder.AddServiceRegion(warehouse, "GB");

                var shippingOption = dataBuilder.CreateShippingOption("Quantity Tier Parcel", warehouse, fixedCost: 5.00m);
                shippingOption.SetQuantityTiers(
                [
                    new ShippingQuantityTier
                    {
                        Id = Guid.NewGuid(),
                        CountryCode = "*",
                        MinQuantity = 1,
                        MaxQuantity = 3,
                        Rate = 5.00m,
                        RateMode = ShippingQuantityTierRateMode.FixedPerOrder
                    },
                    new ShippingQuantityTier
                    {
                        Id = Guid.NewGuid(),
                        CountryCode = "*",
                        MinQuantity = 3,
                        MaxQuantity = null,
                        Rate = 9.00m,
                        RateMode = ShippingQuantityTierRateMode.FixedPerOrder
                    }
                ]);
                SetupFlatRateQuote(shippingOption, "GBP");

                var productRoot = dataBuilder.CreateProductRoot("Ceramic Mug", taxGroup);
                var product = dataBuilder.CreateProduct("Ceramic Mug - White", productRoot, price: 20.00m);
                product.Sku = "SKU-BUG06-MUG";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50);

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                var basket = _checkoutService.CreateBasket("GBP");
                await _checkoutService.AddToBasketAsync(basket, _checkoutService.CreateLineItem(product, 1), "GB");
                basket.Shipping.ShouldBe(5.00m);

                // Cross tier boundary to 3 items -> shipping must re-quote to £9.00 (not stay stuck at £5.00)
                await _checkoutService.AddToBasketAsync(basket, _checkoutService.CreateLineItem(product, 2), "GB");
                basket.ItemCount.ShouldBe(3);
                basket.Shipping.ShouldBe(9.00m);

                // Reduce quantity back to 2 items -> shipping must re-quote back to £5.00
                basket.LineItems.Single(li => li.LineItemType == LineItemType.Product).Quantity = 2;
                await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                {
                    Basket = basket,
                    CountryCode = "GB"
                });
                basket.Shipping.ShouldBe(5.00m);
            });
    }

    [Fact]
    public async Task BUG03_TaxExemptGrossShipping_BasketInvoiceDraftOrderAndInvoiceEdit_AllStripShippingVatAndNeverCompound()
    {
        // UK gross store (PricesIncludeTax = true, ShippingPricesIncludeTax = true, 20% VAT):
        // £24.00 gross product + £12.00 gross shipping for a tax-exempt B2B customer:
        // Expected: Product £20.00, Shipping £10.00, Tax £0.00, Total £30.00 across
        // BasketCalculationService (repeated 3x), DraftOrderService, InvoiceService, and InvoiceEditService.
        await WithStoreSettingsAsync(
            s =>
            {
                s.StoreCurrencyCode = "GBP";
                s.PricesIncludeTax = true;
                s.ShippingPricesIncludeTax = true;
                s.HomeTaxCountryCode = "GB";
                s.DefaultShippingCountry = "GB";
            },
            async () =>
            {
                _fixture.TaxProviderManagerMock
                    .Setup(m => m.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

                var dataBuilder = _fixture.CreateDataBuilder();
                var taxGroup = dataBuilder.CreateTaxGroup("UK Standard 20%", 20m);
                var warehouse = dataBuilder.CreateWarehouse("London WH", "GB");
                dataBuilder.AddServiceRegion(warehouse, "GB");
                var shippingOption = dataBuilder.CreateShippingOption("UK Gross Courier", warehouse, fixedCost: 12.00m);
                SetupFlatRateQuote(shippingOption, "GBP");

                var productRoot = dataBuilder.CreateProductRoot("B2B Gross Widget", taxGroup);
                var product = dataBuilder.CreateProduct("B2B Gross Widget", productRoot, price: 24.00m);
                product.Sku = "SKU-BUG03-WIDGET";
                dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
                dataBuilder.CreateProductWarehouse(product, warehouse, stock: 25);

                var exemptCustomer = dataBuilder.CreateCustomer("exempt-uk@example.com", "B2B", "Exempt");
                exemptCustomer.TaxExempt = true;
                exemptCustomer.MemberKey = Guid.NewGuid();

                await dataBuilder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();

                (await _taxService.CreateTaxGroupRate(taxGroup.Id, "GB", null, 20m)).Success.ShouldBeTrue();

                // 1. BasketCalculationService repeated 3 times in a row -> £20 + £10 = £30, never £8.33
                var basket = _checkoutService.CreateBasket("GBP");
                basket.CustomerId = exemptCustomer.Id;
                basket.BillingAddress = dataBuilder.CreateTestAddress(exemptCustomer.Email, "GB", "B2B", "Exempt");
                basket.ShippingAddress = dataBuilder.CreateTestAddress(exemptCustomer.Email, "GB", "B2B", "Exempt");
                basket.LineItems.Add(_checkoutService.CreateLineItem(product, 1));

                for (var i = 0; i < 3; i++)
                {
                    await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
                    {
                        Basket = basket,
                        CountryCode = "GB"
                    });

                    basket.AdjustedSubTotal.ShouldBe(20.00m);
                    basket.Shipping.ShouldBe(10.00m);
                    basket.Tax.ShouldBe(0m);
                    basket.Total.ShouldBe(30.00m);
                }

                // 2. DraftOrderService parity check -> £30.00
                var draftResult = await _draftOrderService.CreateAsync(new CreateDraftOrderDto
                {
                    CustomerId = exemptCustomer.Id,
                    CustomerEmail = exemptCustomer.Email,
                    CurrencyCode = "GBP",
                    TaxExempt = true,
                    ShippingAmount = 12.00m,
                    BillingAddress = new AddressDto { Name = "B2B Exempt", CountryCode = "GB", Email = exemptCustomer.Email },
                    ShippingAddress = new AddressDto { Name = "B2B Exempt", CountryCode = "GB", Email = exemptCustomer.Email },
                    LineItems =
                    [
                        new CreateDraftOrderLineItemDto
                        {
                            ProductId = product.Id,
                            WarehouseId = warehouse.Id,
                            Sku = product.Sku,
                            Name = product.Name ?? "B2B Gross Widget",
                            Quantity = 1,
                            UnitPrice = 24.00m,
                            IsTaxable = true,
                            TaxGroupId = taxGroup.Id
                        }
                    ]
                });
                draftResult.Success.ShouldBeTrue();
                var draft = draftResult.ResultObject.ShouldNotBeNull();
                draft.Tax.ShouldBe(0m);
                draft.Total.ShouldBe(30.00m);

                // 3. InvoiceService.CreateOrderFromBasketAsync -> £20 + £10 = £30 (matches DraftOrderService!)
                var session = new CheckoutSession
                {
                    BasketId = basket.Id,
                    BillingAddress = dataBuilder.CreateTestAddress(exemptCustomer.Email, "GB", "B2B", "Exempt"),
                    ShippingAddress = dataBuilder.CreateTestAddress(exemptCustomer.Email, "GB", "B2B", "Exempt"),
                    SelectedShippingOptions = new Dictionary<Guid, string>
                    {
                        [warehouse.Id] = SelectionKeyExtensions.ForShippingOption(shippingOption.Id)
                    }
                };

                var invoiceResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);
                invoiceResult.Success.ShouldBeTrue();
                var invoice = invoiceResult.ResultObject.ShouldNotBeNull();
                invoice.AdjustedSubTotal.ShouldBe(20.00m);
                invoice.Tax.ShouldBe(0m);
                invoice.Total.ShouldBe(30.00m);
                invoice.Total.ShouldBe(draft.Total);

                // S14-05: Assert persisted Order.ShippingCost reconciles with stripped £10.00 net shipping
                await using (var initialOrderDb = _fixture.CreateDbContext())
                {
                    var initialOrder = await initialOrderDb.Orders.SingleAsync(o => o.InvoiceId == invoice.Id);
                    initialOrder.ShippingCost.ShouldBe(10.00m);
                }

                // 4. InvoiceEditService: GetInvoiceForEdit, PreviewInvoiceEdit, and EditInvoice preserve £10 stripped shipping & £30 total
                _fixture.DbContext.ChangeTracker.Clear();
                var editView = await _invoiceEditService.GetInvoiceForEditAsync(invoice.Id);
                editView.ShouldNotBeNull();
                editView.AdjustedSubTotal.ShouldBe(20.00m);
                editView.ShippingTotal.ShouldBe(10.00m);
                editView.Tax.ShouldBe(0m);
                editView.Total.ShouldBe(30.00m);

                var preview = await _invoiceEditService.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto
                {
                    EditReason = "Verify exempt gross shipping preview"
                });
                preview.ShouldNotBeNull();
                preview.AdjustedSubTotal.ShouldBe(20.00m);
                preview.ShippingTotal.ShouldBe(10.00m);
                preview.Tax.ShouldBe(0m);
                preview.Total.ShouldBe(30.00m);

                var orderId = editView.Orders.Single().Id;

                var editToHigherShipping = await _invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
                {
                    InvoiceId = invoice.Id,
                    Request = new EditInvoiceDto
                    {
                        OrderShippingUpdates =
                        [
                            new OrderShippingUpdateDto
                            {
                                OrderId = orderId,
                                ShippingCost = 24.00m
                            }
                        ],
                        EditReason = "Increase gross shipping on tax-exempt invoice"
                    },
                    AuthorId = Guid.NewGuid(),
                    AuthorName = "Audit Test"
                });
                editToHigherShipping.Success.ShouldBeTrue();

                await using (var verifyDb1 = _fixture.CreateDbContext())
                {
                    var afterFirstEdit = await verifyDb1.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
                    afterFirstEdit.AdjustedSubTotal.ShouldBe(20.00m);
                    afterFirstEdit.Tax.ShouldBe(0m);
                    afterFirstEdit.Total.ShouldBe(40.00m); // £20 product + £20 stripped shipping (£24 / 1.20)
                    afterFirstEdit.Orders!.Single().ShippingCost.ShouldBe(20.00m);
                }

                var editBackTo12 = await _invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
                {
                    InvoiceId = invoice.Id,
                    Request = new EditInvoiceDto
                    {
                        OrderShippingUpdates =
                        [
                            new OrderShippingUpdateDto
                            {
                                OrderId = orderId,
                                ShippingCost = 12.00m
                            }
                        ],
                        EditReason = "Restore £12 gross shipping on tax-exempt invoice"
                    },
                    AuthorId = Guid.NewGuid(),
                    AuthorName = "Audit Test"
                });
                editBackTo12.Success.ShouldBeTrue();

                await using var verifyDb = _fixture.CreateDbContext();
                var persistedInvoice = await verifyDb.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
                persistedInvoice.AdjustedSubTotal.ShouldBe(20.00m);
                persistedInvoice.Tax.ShouldBe(0m);
                persistedInvoice.Total.ShouldBe(30.00m);
                persistedInvoice.Orders!.Single().ShippingCost.ShouldBe(10.00m);
            });
    }

    [Fact]
    public void BUG03_TaxExemptGrossShipping_FixedHomeShippingRateDiffersFromProductRate_UsesHomeShippingRate()
    {
        // Product at 5% reduced VAT (£10.50 gross -> £10.00 net), Shipping at 20% standard VAT (£12.00 gross -> £10.00 net).
        // TaxCalculationService must honor HomeTaxRate (20%) for shipping instead of letting ShippingTaxRate = 0m override it.
        var reducedTaxGroupId = Guid.NewGuid();
        var productLine = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "REDUCED-5",
            Name = "Reduced VAT Book",
            LineItemType = LineItemType.Product,
            Amount = 10.50m,
            Quantity = 1,
            IsTaxable = true,
            TaxGroupId = reducedTaxGroupId,
            TaxRate = 5m
        };

        var result = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine],
            ShippingAmount = 12.00m,
            TaxableShippingAmount = 12.00m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false,
            ShippingTaxRate = 0m,
            IsTaxExempt = true,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            HomeTaxRate = 20m,
            HomeTaxRatesByGroup = new Dictionary<Guid, decimal> { [reducedTaxGroupId] = 5m }
        });

        result.AdjustedSubTotal.ShouldBe(10.00m);
        result.Shipping.ShouldBe(10.00m);
        result.Tax.ShouldBe(0m);
        result.Total.ShouldBe(20.00m);
    }

    [Fact]
    public void BUG10_LineItemService_ZeroDecimalJpyShipping_RoundsShippingWithZeroTaxResidue()
    {
        var productLine = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "JPY-ITEM",
            Name = "Matcha Set",
            LineItemType = LineItemType.Product,
            Amount = 12345m,
            Quantity = 1,
            IsTaxable = false,
            TaxRate = 0m
        };

        var result = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine],
            ShippingAmount = 925.875m,
            CurrencyCode = "JPY",
            IsShippingTaxable = false
        });

        result.Shipping.ShouldBe(926m);
        result.Tax.ShouldBe(0m);
        result.Total.ShouldBe(13271m);
    }

    private async Task WithStoreSettingsAsync(Action<MerchelloSettings> configure, Func<Task> action)
    {
        var s = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var prevCurrency = s.StoreCurrencyCode;
        var prevPricesIncTax = s.PricesIncludeTax;
        var prevShipIncTax = s.ShippingPricesIncludeTax;
        var prevDynamicVat = s.EnableCrossBorderDynamicVat;
        var prevRounding = s.OrderRoundingMode;
        var prevHomeTaxCountry = s.HomeTaxCountryCode;
        var prevDefaultShippingCountry = s.DefaultShippingCountry;
        try
        {
            configure(s);
            await action();
        }
        finally
        {
            s.StoreCurrencyCode = prevCurrency;
            s.PricesIncludeTax = prevPricesIncTax;
            s.ShippingPricesIncludeTax = prevShipIncTax;
            s.EnableCrossBorderDynamicVat = prevDynamicVat;
            s.OrderRoundingMode = prevRounding;
            s.HomeTaxCountryCode = prevHomeTaxCountry;
            s.DefaultShippingCountry = prevDefaultShippingCountry;
        }
    }

    private void SetupFlatRateQuote(ShippingOption shippingOption, string currencyCode)
    {
        var costResolver = _fixture.GetService<IShippingCostResolver>();
        _fixture.ShippingQuoteServiceMock
            .Setup(x => x.GetQuotesAsync(
                It.IsAny<Basket>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket basket, string countryCode, string? regionCode, CancellationToken _) =>
            {
                var itemQuantity = basket.LineItems
                    .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                    .Sum(li => li.Quantity);
                var subTotal = basket.LineItems
                    .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                    .Sum(li => li.Amount * li.Quantity);
                var cost = costResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
                {
                    ShippingOption = shippingOption,
                    CountryCode = countryCode,
                    RegionCode = regionCode,
                    OrderSubTotal = subTotal,
                    ItemQuantity = itemQuantity
                });
                if (!cost.HasValue)
                {
                    return Array.Empty<ShippingRateQuote>();
                }

                return new[]
                {
                    new ShippingRateQuote
                    {
                        ProviderKey = "flat-rate",
                        ProviderName = "Flat Rate",
                        ServiceLevels =
                        [
                            new ShippingServiceLevel
                            {
                                ServiceCode = shippingOption.Id.ToString(),
                                ServiceName = shippingOption.Name ?? "Standard",
                                TotalCost = cost.Value,
                                CurrencyCode = currencyCode
                            }
                        ]
                    }
                };
            });
    }
}
