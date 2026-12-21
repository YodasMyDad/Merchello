using System.Net;
using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Helpers;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Discounts;

[Collection("Integration Tests")]
public class AdversarialAuditFinancialTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDiscountService _discountService;
    private readonly IDiscountEngine _discountEngine;
    private readonly IBuyXGetYCalculator _buyXGetYCalculator;
    private readonly ICurrencyService _currencyService;

    public AdversarialAuditFinancialTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _discountService = fixture.GetService<IDiscountService>();
        _discountEngine = fixture.GetService<IDiscountEngine>();
        _buyXGetYCalculator = fixture.GetService<IBuyXGetYCalculator>();
        _currencyService = fixture.GetService<ICurrencyService>();
    }

    private static DiscountContext BuildOrderContext(
        decimal subTotal = 100m,
        decimal shippingTotal = 0m,
        string currencyCode = "USD",
        string? presentmentCurrencyCode = null,
        decimal? presentmentToStoreRate = null,
        DiscountSelectionMode selectionMode = DiscountSelectionMode.Priority,
        bool pricesIncludeTax = false,
        bool isTaxExempt = false,
        decimal lineTaxRate = 0m,
        bool lineIsTaxable = false)
    {
        var lineItemId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var productRootId = Guid.NewGuid();
        return new DiscountContext
        {
            SubTotal = subTotal,
            ShippingTotal = shippingTotal,
            CurrencyCode = currencyCode,
            PresentmentCurrencyCode = presentmentCurrencyCode,
            PresentmentToStoreRate = presentmentToStoreRate,
            SelectionMode = selectionMode,
            PricesIncludeTax = pricesIncludeTax,
            IsTaxExempt = isTaxExempt,
            ShippingAddress = new Address { CountryCode = "US" },
            LineItems =
            [
                new DiscountContextLineItem
                {
                    LineItemId = lineItemId,
                    ProductId = productId,
                    ProductRootId = productRootId,
                    Sku = "AUDIT-SKU-1",
                    Quantity = 1,
                    UnitPrice = subTotal,
                    LineTotal = subTotal,
                    IsTaxable = lineIsTaxable,
                    TaxRate = lineTaxRate
                }
            ]
        };
    }

    #region P0-1: Tiered FreeShipping Below Threshold

    [Fact]
    public async Task FreeShipping_TieredBelowThresholdAndZeroPercent_ReturnZero_WhileLegacyUntieredZeroGrantsFree()
    {
        var tieredShipping = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Spend $100 for Free Shipping",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 0m
        };
        tieredShipping.SetTiers([
            new DiscountTier { MinThreshold = 100m, ValueType = DiscountValueType.Free, Value = 0m }
        ]);

        var belowResult = await _discountEngine.CalculateAsync(tieredShipping, BuildOrderContext(subTotal: 50m, shippingTotal: 15m));
        belowResult.Success.ShouldBeTrue();
        belowResult.ShippingDiscountAmount.ShouldBe(0m);
        belowResult.TotalDiscountAmount.ShouldBe(0m);

        var aboveResult = await _discountEngine.CalculateAsync(tieredShipping, BuildOrderContext(subTotal: 120m, shippingTotal: 15m));
        aboveResult.Success.ShouldBeTrue();
        aboveResult.ShippingDiscountAmount.ShouldBe(15m);

        var zeroPctShipping = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "0% Off Shipping",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 0m
        };
        var zeroPctResult = await _discountEngine.CalculateAsync(zeroPctShipping, BuildOrderContext(subTotal: 100m, shippingTotal: 15m));
        zeroPctResult.Success.ShouldBeTrue();
        zeroPctResult.ShippingDiscountAmount.ShouldBe(0m);

        var legacyUntieredZero = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Legacy Untiered Free Shipping",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 0m
        };
        var legacyResult = await _discountEngine.CalculateAsync(legacyUntieredZero, BuildOrderContext(subTotal: 100m, shippingTotal: 15m));
        legacyResult.Success.ShouldBeTrue();
        legacyResult.ShippingDiscountAmount.ShouldBe(15m);
    }

    #endregion

    #region P0-2: FX Cache Miss Fail-Closed

    [Fact]
    public async Task CurrencyValues_MissingFxRate_FailsClosedToStoreCurrencyBaseValue_InEngineAndBuyXGetY()
    {
        var orderDiscount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Fixed Multi-Currency Off",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m
        };
        orderDiscount.SetCurrencyValues(new Dictionary<string, decimal>
        {
            ["JPY"] = 1500m,
            ["USD"] = 10m
        });

        var fxMissCtx = BuildOrderContext(
            subTotal: 2000m,
            currencyCode: "USD",
            presentmentCurrencyCode: "JPY",
            presentmentToStoreRate: null);
        var fxMissResult = await _discountEngine.CalculateAsync(orderDiscount, fxMissCtx);
        fxMissResult.Success.ShouldBeTrue();
        fxMissResult.OrderDiscountAmount.ShouldBe(10m);

        var fxHitCtx = BuildOrderContext(
            subTotal: 2000m,
            currencyCode: "USD",
            presentmentCurrencyCode: "JPY",
            presentmentToStoreRate: 0.0067m);
        var fxHitResult = await _discountEngine.CalculateAsync(orderDiscount, fxHitCtx);
        fxHitResult.Success.ShouldBeTrue();
        fxHitResult.OrderDiscountAmount.ShouldBe(10.05m);

        // BuyXGetYCalculator fail-closed check
        var bxgyDiscount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "BXGY Multi-Currency Fixed",
            Category = DiscountCategory.BuyXGetY,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m
        };
        bxgyDiscount.SetCurrencyValues(new Dictionary<string, decimal>
        {
            ["JPY"] = 1500m
        });
        bxgyDiscount.SetBuyXGetYConfig(new DiscountBuyXGetYConfig
        {
            BuyTriggerType = BuyXTriggerType.MinimumQuantity,
            BuyTriggerValue = 1m,
            BuyTargetType = DiscountTargetType.AllProducts,
            GetQuantity = 1,
            GetTargetType = DiscountTargetType.AllProducts,
            GetValueType = DiscountValueType.FixedAmount,
            GetValue = 10m,
            SelectionMethod = BuyXGetYSelectionMethod.Cheapest
        });

        var bxgyCtx = BuildOrderContext(
            subTotal: 2000m,
            currencyCode: "USD",
            presentmentCurrencyCode: "JPY",
            presentmentToStoreRate: null);
        bxgyCtx.LineItems[0].Quantity = 2;
        bxgyCtx.LineItems[0].UnitPrice = 1000m;
        bxgyCtx.LineItems[0].LineTotal = 2000m;

        var bxgyResult = _buyXGetYCalculator.Calculate(bxgyDiscount, bxgyCtx);
        bxgyResult.Success.ShouldBeTrue();
        bxgyResult.ProductDiscountAmount.ShouldBe(10m);
    }

    #endregion

    #region P1-3: BestDiscountWins Proper Subset Solver

    [Fact]
    public async Task BestDiscountWins_AllCombinableWithTiers_SelectsOptimalProperSubsetOverFullSet()
    {
        var discountA = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$15 Off Order (P1)",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 15m,
            Priority = 10,
            CanCombineWithOrderDiscounts = true,
            CanCombineWithShippingDiscounts = true,
            CanCombineWithProductDiscounts = true
        };

        var discountB = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Tiered $30 Off Over $95 (P2)",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 0m,
            Priority = 20,
            CanCombineWithOrderDiscounts = true,
            CanCombineWithShippingDiscounts = true,
            CanCombineWithProductDiscounts = true
        };
        discountB.SetTiers([
            new DiscountTier { MinThreshold = 95m, ValueType = DiscountValueType.FixedAmount, Value = 30m }
        ]);

        var discountC = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$12 Off Shipping (P3)",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 12m,
            Priority = 30,
            CanCombineWithOrderDiscounts = true,
            CanCombineWithShippingDiscounts = true,
            CanCombineWithProductDiscounts = true
        };

        var ctx = BuildOrderContext(
            subTotal: 100m,
            shippingTotal: 12m,
            selectionMode: DiscountSelectionMode.BestDiscountWins);

        var selected = await _discountEngine.SelectCombinableDiscountsAsync([discountA, discountB, discountC], ctx);

        // [A, B, C] yields $15 + $0 + $12 = $27; [B, C] yields $30 + $12 = $42
        selected.Select(d => d.Id).ShouldBe([discountB.Id, discountC.Id], ignoreOrder: true);
    }

    #endregion

    #region P1-4: BuyXGetY ApplyAfterTax MaxDiscountAmount Cap

    [Fact]
    public async Task BuyXGetY_ApplyAfterTax_MaxDiscountAmount_CapsGrossSavingsProportionally()
    {
        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "BOGO After-Tax Capped at $60 Gross",
            Category = DiscountCategory.BuyXGetY,
            Method = DiscountMethod.Automatic,
            ApplyAfterTax = true,
            MaxDiscountAmount = 60m
        };
        discount.SetBuyXGetYConfig(new DiscountBuyXGetYConfig
        {
            BuyTriggerType = BuyXTriggerType.MinimumQuantity,
            BuyTriggerValue = 1m,
            BuyTargetType = DiscountTargetType.AllProducts,
            GetQuantity = 1,
            GetTargetType = DiscountTargetType.AllProducts,
            GetValueType = DiscountValueType.Free,
            GetValue = 100m,
            SelectionMethod = BuyXGetYSelectionMethod.Cheapest
        });

        // Case 1: $100 pre-tax ($120 gross with 20% VAT) -> gross cap $60 => pre-tax must be capped to $50
        var ctx100 = BuildOrderContext(
            subTotal: 200m,
            pricesIncludeTax: false,
            isTaxExempt: false,
            lineIsTaxable: true,
            lineTaxRate: 20m);
        ctx100.LineItems[0].Quantity = 2;
        ctx100.LineItems[0].UnitPrice = 100m;
        ctx100.LineItems[0].LineTotal = 200m;

        var res100 = await _discountEngine.CalculateAsync(discount, ctx100);
        res100.Success.ShouldBeTrue();
        res100.TotalDiscountAmount.ShouldBe(50m);
        _currencyService.Round(res100.TotalDiscountAmount * 1.20m, "USD").ShouldBe(60m);

        // Case 2: $55 pre-tax ($66 gross with 20% VAT) -> pre-tax < $60, but gross ($66) exceeds $60 cap => capped to $50 pre-tax
        var ctx55 = BuildOrderContext(
            subTotal: 110m,
            pricesIncludeTax: false,
            isTaxExempt: false,
            lineIsTaxable: true,
            lineTaxRate: 20m);
        ctx55.LineItems[0].Quantity = 2;
        ctx55.LineItems[0].UnitPrice = 55m;
        ctx55.LineItems[0].LineTotal = 110m;

        var res55 = await _discountEngine.CalculateAsync(discount, ctx55);
        res55.Success.ShouldBeTrue();
        res55.TotalDiscountAmount.ShouldBe(50m);
    }

    #endregion

    #region P1-6: Mixed RatesIncludeTax Multi-Warehouse Shipping Tax

    [Fact]
    public void CalculateNetTaxableShipping_UsesExplicitTaxableShippingDiscountAmount_AndFallsBackWhenAbsent()
    {
        // Mixed basket: $10 taxable shipping + $10 RatesIncludeTax shipping = $20 total ($10 taxable)
        var discountOnTaxable = new LineItem
        {
            Id = Guid.NewGuid(),
            LineItemType = LineItemType.Discount,
            Amount = -10m,
            Quantity = 1,
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping),
                [LineItemTaxCalculationExtensions.TaxableShippingDiscountAmountExtendedDataKey] = "10"
            }
        };

        var netTaxableWhenTaxableDiscounted = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
            [discountOnTaxable],
            shippingTotal: 20m,
            taxableShippingTotal: 10m,
            _currencyService,
            "USD");
        netTaxableWhenTaxableDiscounted.ShouldBe(0m);

        var discountOnTaxInclusive = new LineItem
        {
            Id = Guid.NewGuid(),
            LineItemType = LineItemType.Discount,
            Amount = -10m,
            Quantity = 1,
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping),
                [LineItemTaxCalculationExtensions.TaxableShippingDiscountAmountExtendedDataKey] = "0"
            }
        };

        var netTaxableWhenInclusiveDiscounted = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
            [discountOnTaxInclusive],
            shippingTotal: 20m,
            taxableShippingTotal: 10m,
            _currencyService,
            "USD");
        netTaxableWhenInclusiveDiscounted.ShouldBe(10m);

        // Legacy fallback (no TaxableShippingDiscountAmount key) -> pro-rata: 10 * (10 / 20) = 5
        var legacyDiscount = new LineItem
        {
            Id = Guid.NewGuid(),
            LineItemType = LineItemType.Discount,
            Amount = -10m,
            Quantity = 1,
            ExtendedData = new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping)
            }
        };

        var legacyNetTaxable = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
            [legacyDiscount],
            shippingTotal: 20m,
            taxableShippingTotal: 10m,
            _currencyService,
            "USD");
        legacyNetTaxable.ShouldBe(5m);
    }

    #endregion

    #region P1-12 & P2-2: FirstOrderOnly Multi-Store, ShippingEmail & Abandoned Checkout

    [Fact]
    public async Task FirstOrderOnly_SecondaryStoreIsolatedFromNullStore_MatchesShippingEmail_AndIgnoresAbandonedUnpaidCheckout()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var builder = _fixture.CreateDataBuilder();

        // 1. Legacy default-store paid invoice (StoreId == null)
        var legacyCustomer = builder.CreateCustomer("legacy-first@example.com", "Legacy", "Buyer");
        var legacyInvoice = builder.CreateInvoice("legacy-first@example.com", total: 50m, customer: legacyCustomer);
        legacyInvoice.StoreId = null;

        // 2. Paid invoice matched only via ShippingAddress.Email
        var shipEmailCustomer = builder.CreateCustomer("alt-billing@example.com", "Ship", "Buyer");
        var shipEmailInvoice = builder.CreateInvoice("alt-billing@example.com", total: 60m, customer: shipEmailCustomer);
        shipEmailInvoice.StoreId = storeAId;
        shipEmailInvoice.ShippingAddress = new Address { Email = "shared-ship@example.com", CountryCode = "US" };

        // 3. Abandoned unpaid checkout invoice from an earlier basket (BasketId != null, zero payments)
        var abandonedCustomer = builder.CreateCustomer("abandoned-first@example.com", "Abandoned", "Buyer");
        var abandonedInvoice = builder.CreateInvoice("abandoned-first@example.com", total: 75m, customer: abandonedCustomer);
        abandonedInvoice.BasketId = Guid.NewGuid();
        abandonedInvoice.StoreId = storeAId;

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Secondary store (isDefaultStore: false) MUST NOT treat legacy StoreId == null invoice as a prior order
        var secondaryStoreHasPrior = await DiscountService.HasPriorOrdersInDbContextAsync(
            _fixture.DbContext,
            legacyCustomer.Id,
            "legacy-first@example.com",
            storeId: storeBId,
            excludeBasketId: null,
            excludeInvoiceId: null,
            excludedInvoiceIds: null,
            ct: CancellationToken.None,
            isDefaultStore: false);
        secondaryStoreHasPrior.ShouldBeFalse();

        // Default store (isDefaultStore: true) MUST include legacy StoreId == null invoice
        var defaultStoreHasPrior = await DiscountService.HasPriorOrdersInDbContextAsync(
            _fixture.DbContext,
            legacyCustomer.Id,
            "legacy-first@example.com",
            storeId: storeAId,
            excludeBasketId: null,
            excludeInvoiceId: null,
            excludedInvoiceIds: null,
            ct: CancellationToken.None,
            isDefaultStore: true);
        defaultStoreHasPrior.ShouldBeTrue();

        // ShippingEmail matches prior order even when billingEmail is brand-new
        var shippingEmailMatched = await DiscountService.HasPriorOrdersInDbContextAsync(
            _fixture.DbContext,
            customerId: null,
            email: "brand-new-billing@example.com",
            storeId: storeAId,
            excludeBasketId: null,
            excludeInvoiceId: null,
            excludedInvoiceIds: null,
            ct: CancellationToken.None,
            isDefaultStore: true,
            shippingEmail: "shared-ship@example.com");
        shippingEmailMatched.ShouldBeTrue();

        // Abandoned unpaid checkout invoice from a DIFFERENT basket MUST NOT block FirstOrderOnly
        var newBasketId = Guid.NewGuid();
        var abandonedBlockedAsync = await _discountService.HasPriorOrdersAsync(
            abandonedCustomer.Id,
            "abandoned-first@example.com",
            excludeBasketId: newBasketId);
        abandonedBlockedAsync.ShouldBeFalse();

        var abandonedBlockedInCtx = await DiscountService.HasPriorOrdersInDbContextAsync(
            _fixture.DbContext,
            abandonedCustomer.Id,
            "abandoned-first@example.com",
            storeId: storeAId,
            excludeBasketId: newBasketId,
            excludeInvoiceId: null,
            excludedInvoiceIds: null,
            ct: CancellationToken.None,
            isDefaultStore: true);
        abandonedBlockedInCtx.ShouldBeFalse();
    }

    #endregion

    #region P3-2: CSV Formula Injection Unicode Whitespace

    [Fact]
    public void BulkCouponCsvExport_EscapeCsvField_NeutralizesUnicodeWhitespaceFormulaInjection()
    {
        var nbspFormula = "\u00A0=CMD|' /C calc'!A0";
        var escaped = BulkCouponCsvExportActionResult.EscapeCsvField(nbspFormula);
        escaped.ShouldStartWith("'");

        var emSpacePlus = "\u2003+1+2";
        BulkCouponCsvExportActionResult.EscapeCsvField(emSpacePlus).ShouldStartWith("'");
    }

    #endregion

    #region P0-3 & P1-11: $0 Webhook Balance Guard & Null-Invoice Checkout Guard

    [Fact]
    public async Task PaymentWebhookController_ZeroAmountWebhook_BlocksUnpaidInvoiceAndAllowsZeroBalanceInvoice()
    {
        var unpaidInvoiceId = Guid.NewGuid();
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        var paymentServiceMock = new Mock<IPaymentService>();
        var invoiceServiceMock = new Mock<IInvoiceService>();
        var securityServiceMock = new Mock<IWebhookSecurityService>();
        var providerMock = new Mock<IPaymentProvider>();

        var registered = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true });
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);
        providerMock
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                EventId = "evt_seti_unpaid",
                TransactionId = "seti_unpaid_1",
                InvoiceId = unpaidInvoiceId,
                Amount = 0m,
                CurrencyCode = "USD"
            });

        securityServiceMock
            .Setup(s => s.TryMarkAsProcessingAsync("stripe", "evt_seti_unpaid", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var unpaidInvoice = new Invoice
        {
            Id = unpaidInvoiceId,
            Total = 50m,
            CurrencyCode = "USD",
            StoreCurrencyCode = "USD",
            Payments = []
        };
        invoiceServiceMock
            .Setup(i => i.GetInvoiceAsync(unpaidInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(unpaidInvoice);
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails
            {
                Status = InvoicePaymentStatus.Unpaid,
                BalanceDue = 50m
            });

        var controller = new PaymentWebhookController(
            providerManagerMock.Object,
            paymentServiceMock.Object,
            invoiceServiceMock.Object,
            securityServiceMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var bytes = Encoding.UTF8.GetBytes("""{"id":"evt_seti_unpaid"}""");
        httpContext.Request.Body = new MemoryStream(bytes);
        httpContext.Request.ContentLength = bytes.Length;
        httpContext.Request.ContentType = "application/json";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var response = await controller.HandleWebhook("stripe");
        response.ShouldBeOfType<OkObjectResult>();

        paymentServiceMock.Verify(
            p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
        invoiceServiceMock.Verify(
            i => i.PublishDeferredInvoiceNotificationsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Now verify $0 webhook IS accepted when BalanceDue <= 0 (e.g. $0 free-trial invoice)
        var paidZeroInvoiceId = Guid.NewGuid();
        var zeroInvoice = new Invoice
        {
            Id = paidZeroInvoiceId,
            Total = 0m,
            CurrencyCode = "USD",
            StoreCurrencyCode = "USD",
            Payments = []
        };
        providerMock
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                EventId = "evt_seti_zero",
                TransactionId = "seti_zero_1",
                InvoiceId = paidZeroInvoiceId,
                Amount = 0m,
                CurrencyCode = "USD"
            });
        securityServiceMock
            .Setup(s => s.TryMarkAsProcessingAsync("stripe", "evt_seti_zero", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        invoiceServiceMock
            .Setup(i => i.GetInvoiceAsync(paidZeroInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(zeroInvoice);
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails
            {
                Status = InvoicePaymentStatus.Paid,
                BalanceDue = 0m
            });
        paymentServiceMock
            .Setup(p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Payment>
            {
                ResultObject = new Payment { Id = Guid.NewGuid(), InvoiceId = paidZeroInvoiceId, Amount = 0m, PaymentSuccess = true }
            });

        var zeroHttpContext = new DefaultHttpContext();
        zeroHttpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var zeroBytes = Encoding.UTF8.GetBytes("""{"id":"evt_seti_zero"}""");
        zeroHttpContext.Request.Body = new MemoryStream(zeroBytes);
        zeroHttpContext.Request.ContentLength = zeroBytes.Length;
        zeroHttpContext.Request.ContentType = "application/json";
        controller.ControllerContext = new ControllerContext { HttpContext = zeroHttpContext };

        var zeroResponse = await controller.HandleWebhook("stripe");
        zeroResponse.ShouldBeOfType<OkObjectResult>();

        paymentServiceMock.Verify(
            p => p.RecordPaymentAsync(It.Is<RecordPaymentParameters>(r => r.InvoiceId == paidZeroInvoiceId && r.Amount == 0m), It.IsAny<CancellationToken>()),
            Times.Once);
        invoiceServiceMock.Verify(
            i => i.PublishDeferredInvoiceNotificationsAsync(paidZeroInvoiceId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void CheckoutPaymentGuardService_NullInvoiceFailsClosed()
    {
        ICheckoutPaymentGuardService guard = new CheckoutPaymentGuardService(
            Mock.Of<IPaymentService>(),
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            Mock.Of<IMemberManager>(),
            new HttpContextAccessor(),
            NullLogger<CheckoutPaymentGuardService>.Instance);

        var paidTrialBasket = new Basket
        {
            Total = 50m,
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    LineItemType = LineItemType.Product,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.IsSubscription] = true,
                        [Constants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial] = true
                    }
                }
            ]
        };

        guard.IsEligibleForZeroTotalTrialCheckout(paidTrialBasket, invoice: null, hasVaultedPaymentMethod: true)
            .ShouldBeFalse();
        guard.IsEligibleForZeroTotalTrialCheckout(basket: null, invoice: null, hasVaultedPaymentMethod: true)
            .ShouldBeFalse();

        guard.IsEligibleForZeroBalanceSubscriptionVaultCheckout(paidTrialBasket, invoice: null, hasVaultedPaymentMethod: true, remainingBalanceDue: null)
            .ShouldBeFalse();
        guard.IsEligibleForZeroBalanceSubscriptionVaultCheckout(basket: null, invoice: null, hasVaultedPaymentMethod: true, remainingBalanceDue: null)
            .ShouldBeFalse();

        // When basket.Total == 0m with subscription product, eligible for zero-balance vault checkout
        paidTrialBasket.Total = 0m;
        guard.IsEligibleForZeroBalanceSubscriptionVaultCheckout(paidTrialBasket, invoice: null, hasVaultedPaymentMethod: true, remainingBalanceDue: null)
            .ShouldBeTrue();
    }

    #endregion

    #region P1-7, P1-8, P2-6 & Inventory Valuation Filtered Totals

    [Fact]
    public async Task Reporting_RefundSplitsTax_ShippingIncTaxIndependent_PaymentFeeTaxBucket_AndInventoryFilteredTotals()
    {
        var day = new DateTime(2026, 8, 15, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 12m);
        var stdTax = builder.CreateTaxGroup("Standard 20%", 20m);
        var feeTax = builder.CreateTaxGroup("Fee VAT 20%", 20m);
        var root = builder.CreateProductRoot("Report Widget", stdTax);
        var prodA = builder.CreateProduct("Healthy Scheduled Sale", root, price: 80m);
        prodA.CostOfGoods = 30m;
        prodA.OnSale = true;
        prodA.PreviousPrice = 100m;
        prodA.SaleStartUtc = DateTime.UtcNow.AddDays(5); // Future sale -> effective price is PreviousPrice ($100)
        prodA.SaleEndUtc = DateTime.UtcNow.AddDays(10);
        builder.CreateProductWarehouse(prodA, warehouse, stock: 50, trackStock: true, reorderPoint: 5);

        var prodB = builder.CreateProduct("Low Stock Item", root, price: 40m);
        prodB.CostOfGoods = 15m;
        builder.CreateProductWarehouse(prodB, warehouse, stock: 2, trackStock: true, reorderPoint: 5);

        // 1. Taxable invoice ($100 net + $20 tax = $120 gross) with full $120 refund -> Returns=$100, Taxes=$0, NetSales=$0
        var refundedInv = builder.CreateInvoice("refunded-tax@example.com", total: 120m);
        refundedInv.DateCreated = day;
        refundedInv.CurrencyCode = "USD";
        refundedInv.StoreCurrencyCode = "USD";
        refundedInv.SubTotal = 100m;
        refundedInv.SubTotalInStoreCurrency = 100m;
        refundedInv.AdjustedSubTotal = 100m;
        refundedInv.Tax = 20m;
        refundedInv.TaxInStoreCurrency = 20m;
        refundedInv.Total = 120m;
        refundedInv.TotalInStoreCurrency = 120m;
        var refundedOrder = builder.CreateOrder(refundedInv, warehouse, shippingOption, OrderStatus.Completed);
        refundedOrder.ShippingCost = 0m;
        refundedOrder.ShippingCostInStoreCurrency = 0m;
        var refundedLine = builder.CreateLineItem(refundedOrder, prodB, quantity: 1, amount: 100m, isTaxable: true, taxRate: 20m);
        refundedLine.AmountInStoreCurrency = 100m;
        refundedLine.IsTaxable = true;
        refundedLine.TaxRate = 20m;

        var pay = builder.CreatePayment(refundedInv, amount: 120m, currencyCode: "USD");
        pay.DateCreated = day;
        var refund = builder.CreatePayment(refundedInv, amount: -120m, currencyCode: "USD");
        refund.PaymentType = PaymentType.Refund;
        refund.ParentPaymentId = pay.Id;
        refund.DateCreated = day;

        // 2. Net-product + Gross-shipping + Taxable PaymentFee invoice in another month for Tax Liability
        var sepDay = new DateTime(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);
        var feeShipInv = builder.CreateInvoice("feeship@example.com", total: 138m);
        feeShipInv.DateCreated = sepDay;
        feeShipInv.CurrencyCode = "USD";
        feeShipInv.StoreCurrencyCode = "USD";
        feeShipInv.PricesIncludeTax = false;
        feeShipInv.SubTotal = 100m;
        feeShipInv.SubTotalInStoreCurrency = 100m;
        feeShipInv.AdjustedSubTotal = 100m;
        feeShipInv.PaymentFee = 5m;
        feeShipInv.PaymentFeeInStoreCurrency = 5m;
        feeShipInv.Tax = 23m; // $20 product + $2 shipping (backed out of $12 gross shipping) + $1 payment fee
        feeShipInv.TaxInStoreCurrency = 23m;
        feeShipInv.Total = 138m;
        feeShipInv.TotalInStoreCurrency = 138m;
        feeShipInv.ExtendedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = true;
        feeShipInv.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;

        var feeShipOrder = builder.CreateOrder(feeShipInv, warehouse, shippingOption, OrderStatus.Completed);
        feeShipOrder.ShippingCost = 12m;
        feeShipOrder.ShippingCostInStoreCurrency = 12m;
        var prodLine = builder.CreateLineItem(feeShipOrder, prodA, quantity: 1, amount: 100m, isTaxable: true, taxRate: 20m);
        prodLine.AmountInStoreCurrency = 100m;
        prodLine.IsTaxable = true;
        prodLine.TaxRate = 20m;
        prodLine.TaxGroupId = stdTax.Id;
        var feeLine = builder.CreateLineItem(
            feeShipOrder,
            name: "Card Surcharge",
            quantity: 1,
            amount: 5m,
            isTaxable: true,
            taxRate: 20m,
            lineItemType: LineItemType.PaymentFee);
        feeLine.AmountInStoreCurrency = 5m;
        feeLine.TaxGroupId = feeTax.Id;

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reportingSvc = new ReportingService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _currencyService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));

        var financialSvc = new FinancialReportingService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _currencyService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", LowStockThreshold = 5 }));

        // Verify P1-7 in both ReportingService and FinancialReportingService
        var augStart = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        var augEnd = new DateTime(2026, 8, 31, 23, 59, 59, DateTimeKind.Utc);
        var breakdown = await reportingSvc.GetSalesBreakdownAsync(augStart, augEnd);
        breakdown.GrossSales.ShouldBe(100m);
        breakdown.Returns.ShouldBe(100m);
        breakdown.NetSales.ShouldBe(0m);
        breakdown.Taxes.ShouldBe(0m);
        breakdown.TotalSales.ShouldBe(0m);

        var dim = await financialSvc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = augStart,
            EndDate = augEnd,
            Dimension = SalesDimension.Channel
        });
        dim.TotalReturns.ShouldBe(100m);
        dim.TotalNetSales.ShouldBe(0m);
        dim.TotalTaxes.ShouldBe(0m);
        dim.TotalSales.ShouldBe(0m);

        // Verify P1-8 & P2-6 in Tax Liability
        var taxLiability = await financialSvc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 9, 30, 23, 59, 59, DateTimeKind.Utc)
        });
        var shipBucket = taxLiability.Items.Single(r => r.TaxGroupName == "Shipping");
        shipBucket.NetSales.ShouldBe(10m); // Backed out of $12 gross shipping even though inv.PricesIncludeTax == false
        shipBucket.TaxCollected.ShouldBe(2m);

        var feeBucket = taxLiability.Items.Single(r => r.TaxGroupId == feeTax.Id);
        feeBucket.NetSales.ShouldBe(5m);
        feeBucket.TaxCollected.ShouldBe(1m);
        taxLiability.TotalTaxCollected.ShouldBe(23m);

        // Verify Inventory Valuation Filtered Totals + Effective Sale Pricing
        var invLowStock = await financialSvc.GetInventoryValuationReportAsync(new InventoryValuationReportParameters
        {
            StartDate = augStart,
            EndDate = new DateTime(2026, 9, 30, 23, 59, 59, DateTimeKind.Utc),
            Filter = InventoryHealthFilter.LowStock,
            Page = 1,
            PageSize = 1
        });
        // Overall totals include prodA (50 * $100 effective non-started-sale price = $5000) + prodB (2 * $40 = $80) = $5080
        invLowStock.TotalInventoryRetailValue.ShouldBe(5080m);
        // Filtered totals reflect ONLY LowStock (prodB: 2 units, cost $30, retail $80)
        invLowStock.FilteredTotalOnHandUnits.ShouldBe(2);
        invLowStock.FilteredTotalInventoryCostValue.ShouldBe(30m);
        invLowStock.FilteredTotalInventoryRetailValue.ShouldBe(80m);
    }

    #endregion

    #region P2-4: ReturnService Per-Line Home VAT on Tax-Exempt Gross Invoice

    [Fact]
    public async Task ReturnService_TaxExemptGrossInvoiceWithZeroedLineRates_ResolvesPerLineHomeVatRates()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("UK WH", "GB");
        var shipOpt = builder.CreateShippingOption("UK Std", warehouse, fixedCost: 0m);
        var stdGroup = builder.CreateTaxGroup("UK Standard 20%", 20m);
        var redGroup = builder.CreateTaxGroup("UK Reduced 5%", 5m);
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = stdGroup.Id, CountryCode = "US", TaxPercentage = 20m });
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = redGroup.Id, CountryCode = "US", TaxPercentage = 5m });
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = stdGroup.Id, CountryCode = "GB", TaxPercentage = 20m });
        _fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = redGroup.Id, CountryCode = "GB", TaxPercentage = 5m });

        var invoice = builder.CreateInvoice("b2b@example.com", total: 200m);
        invoice.CurrencyCode = "GBP";
        invoice.StoreCurrencyCode = "GBP";
        invoice.PricesIncludeTax = true;
        invoice.SubTotal = 225m; // £120 gross (20%) + £105 gross (5%)
        invoice.SubTotalInStoreCurrency = 225m;
        invoice.AdjustedSubTotal = 200m; // £100 net + £100 net after home VAT strip
        invoice.Tax = 0m;
        invoice.TaxInStoreCurrency = 0m;
        invoice.Total = 200m;
        invoice.TotalInStoreCurrency = 200m;
        invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;

        var order = builder.CreateOrder(invoice, warehouse, shipOpt, OrderStatus.Completed);
        order.ShippingCost = 0m;
        order.ShippingCostInStoreCurrency = 0m;
        order.ShippedDate = DateTime.UtcNow.AddDays(-1);
        var lineStd = builder.CreateLineItem(order, name: "Standard Item", quantity: 1, amount: 120m, isTaxable: true, taxRate: 0m);
        lineStd.AmountInStoreCurrency = 120m;
        lineStd.TaxGroupId = stdGroup.Id;
        var lineRed = builder.CreateLineItem(order, name: "Reduced Item", quantity: 1, amount: 105m, isTaxable: true, taxRate: 0m);
        lineRed.AmountInStoreCurrency = 105m;
        lineRed.TaxGroupId = redGroup.Id;

        builder.CreatePayment(invoice, amount: 200m, currencyCode: "GBP");

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var returnService = _fixture.GetService<IReturnService>();
        var eligibility = await returnService.GetReturnEligibilityAsync(new GetReturnEligibilityParameters
        {
            InvoiceId = invoice.Id,
            IsCustomerSelfService = false
        });

        eligibility.IsEligible.ShouldBeTrue();
        eligibility.LineItems.Single(l => l.LineItemId == lineStd.Id).EffectiveRefundableUnitAmount.ShouldBe(100m);
        eligibility.LineItems.Single(l => l.LineItemId == lineRed.Id).EffectiveRefundableUnitAmount.ShouldBe(100m);
    }

    #endregion

    #region P2-5: Store-Currency Partial Dispute Conversion

    [Fact]
    public async Task PaymentService_RecordPaymentDispute_ConvertsStoreCurrencyPartialDisputeViaPricingExchangeRate()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice("fx-dispute@example.com", total: 100m);
        invoice.CurrencyCode = "EUR";
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = 1.25m; // 1 EUR = 1.25 USD
        invoice.TotalInStoreCurrency = 125m;

        var payment = builder.CreatePayment(invoice, amount: 100m, currencyCode: "EUR");
        payment.AmountInStoreCurrency = 125m;
        payment.TransactionId = "pi_fx_dispute_1";
        payment.PaymentProviderAlias = "stripe";

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();
        var res = await paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_fx_partial_1",
            OriginalTransactionId = "pi_fx_dispute_1",
            InvoiceId = invoice.Id,
            IsResolved = true,
            Outcome = "lost",
            Amount = 62.50m, // Store currency USD -> 62.50 / 1.25 = 50.00 EUR
            CurrencyCode = "USD",
            WebhookEventId = "evt_dp_fx_1"
        });

        res.Success.ShouldBeTrue();
        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        var chargeback = payments.Single(p => p.PaymentType == PaymentType.Chargeback);
        Math.Abs(chargeback.Amount).ShouldBe(50m);
    }

    #endregion

    #region P1-2, P2-1, CheckoutValidator, P3-3 & PendingDiscountCode

    [Fact]
    public void SellingPlanPricingHelper_ComputeTaxAdjustedExchangeRate_HandlesBothDirections()
    {
        // storeNet -> targetGross (20% destination VAT)
        SellingPlanPricingHelper.ComputeTaxAdjustedExchangeRate(
            baseExchangeRateFromStore: 1.0m,
            storePricesIncludeTax: false,
            targetPricesIncludeTax: true,
            destinationTaxRate: 20m,
            homeTaxRate: 0m).ShouldBe(1.2m);

        // storeGross (20% home VAT) -> targetNet (7% destination tax ignored; divides by home VAT)
        var grossToNet = SellingPlanPricingHelper.ComputeTaxAdjustedExchangeRate(
            baseExchangeRateFromStore: 1.0m,
            storePricesIncludeTax: true,
            targetPricesIncludeTax: false,
            destinationTaxRate: 7m,
            homeTaxRate: 20m);
        Math.Round(grossToNet, 6).ShouldBe(Math.Round(1m / 1.2m, 6));

        // Same tax basis -> unchanged
        SellingPlanPricingHelper.ComputeTaxAdjustedExchangeRate(
            baseExchangeRateFromStore: 0.85m,
            storePricesIncludeTax: true,
            targetPricesIncludeTax: true,
            destinationTaxRate: 20m,
            homeTaxRate: 20m).ShouldBe(0.85m);
    }

    [Fact]
    public void CheckoutGiftCardHelper_AllocateStoreCredit_ExcludesStaleOwnedStoreCredit()
    {
        var customerId = Guid.NewGuid();
        var staleCardId = Guid.NewGuid();
        var activeCardId = Guid.NewGuid();
        var giftCardSvcMock = new Mock<IGiftCardService>();
        giftCardSvcMock.Setup(s => s.MaskCode(It.IsAny<string>())).Returns("SC-****-1234");

        var currentSession = new List<AppliedGiftCardSessionItem>
        {
            new()
            {
                GiftCardId = staleCardId,
                Code = "SC-STALE",
                MaskedCode = "SC-****-0000",
                CurrencyCode = "USD",
                CardType = GiftCardType.StoreCredit,
                AppliedAmount = 50m,
                AvailableBalance = 50m,
                OwnerCustomerId = customerId
            }
        };

        var activeCards = new List<GiftCard>
        {
            new()
            {
                Id = activeCardId,
                Code = "SC-ACTIVE-1234",
                CurrencyCode = "USD",
                CardType = GiftCardType.StoreCredit,
                CurrentBalance = 40m
            }
        };

        var (success, applied, error) = CheckoutGiftCardHelper.AllocateStoreCreditToSession(
            currentSession,
            activeCards,
            customerId,
            displayTotal: 50m,
            presentmentCurrency: "USD",
            requestedAmount: null,
            giftCardSvcMock.Object,
            _currencyService);

        success.ShouldBeTrue(error);
        applied.Count.ShouldBe(1);
        applied[0].GiftCardId.ShouldBe(activeCardId);
        applied[0].AppliedAmount.ShouldBe(40m);
    }

    [Fact]
    public void CheckoutValidator_AugmentShippingSelections_DropsUnknownClientKeys()
    {
        var validator = new CheckoutValidator(Options.Create(new CheckoutSettings()));
        var groupId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var unknownClientKey = Guid.NewGuid();
        var opt = new ShippingOptionInfo { ShippingOptionId = Guid.NewGuid(), Name = "Std", Cost = 5m };
        var groups = new List<OrderGroup>
        {
            new() { GroupId = groupId, WarehouseId = warehouseId, GroupName = "G1", AvailableShippingOptions = [opt] }
        };

        var augmented = validator.AugmentShippingSelections(groups, new Dictionary<Guid, string>
        {
            [groupId] = opt.SelectionKey,
            [unknownClientKey] = "so:spoofed"
        });

        augmented.ShouldContainKey(groupId);
        augmented.ShouldContainKey(warehouseId);
        augmented.ShouldNotContainKey(unknownClientKey);
    }

    [Fact]
    public async Task SubscriptionsApiController_NullShippingAddress_ReturnsBadRequest()
    {
        var controller = new SubscriptionsApiController(Mock.Of<ISubscriptionService>());
        var dto = new UpdateSubscriptionShippingAddressDto { ShippingAddress = null! };
        var result = await controller.UpdateSubscriptionShippingAddress(Guid.NewGuid(), dto);
        result.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public void PendingDiscountCodeService_ClearPendingCode_PreventsStaleCookieReadInSameRequest()
    {
        var dp = new EphemeralDataProtectionProvider();
        var httpContext = new DefaultHttpContext();
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var svc = new PendingDiscountCodeService(
            accessor,
            dp,
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<ICheckoutSessionService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<PendingDiscountCodeService>.Instance);

        // Mint encrypted cookie via SetPendingCode and feed it into a fresh request's Request.Cookies
        svc.SetPendingCode("WELCOME10").ShouldBeTrue();
        var setCookieHeader = httpContext.Response.Headers.SetCookie.ToString();
        var cookiePrefix = $"{Constants.Cookies.PendingDiscountCode}=";
        var startIdx = setCookieHeader.IndexOf(cookiePrefix, StringComparison.Ordinal);
        startIdx.ShouldBeGreaterThanOrEqualTo(0);
        var valStart = startIdx + cookiePrefix.Length;
        var valEnd = setCookieHeader.IndexOf(';', valStart);
        var rawCookieValue = valEnd >= 0 ? setCookieHeader[valStart..valEnd] : setCookieHeader[valStart..];

        var nextHttpContext = new DefaultHttpContext();
        nextHttpContext.Request.Headers.Cookie = $"{Constants.Cookies.PendingDiscountCode}={rawCookieValue}";
        accessor.HttpContext = nextHttpContext;

        svc.GetPendingCode().ShouldBe("WELCOME10");
        svc.ClearPendingCode();
        svc.GetPendingCode().ShouldBeNull();
    }

    #endregion
}
