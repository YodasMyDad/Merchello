using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.ShopPay;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Filters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Audit;

[Collection("Integration Tests")]
public class ReleasePolishRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICurrencyService _currencyService;

    public ReleasePolishRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _currencyService = _fixture.GetService<ICurrencyService>();
    }

    // -------------------------------------------------------------------------
    // Group A #1: Checkout after-tax IAmountAdjuster row (in-memory & reloaded)
    // -------------------------------------------------------------------------
    [Fact]
    public void CheckoutBasketDisplayAmounts_ExposesPostTaxAdjustments_WhenReloadedFromProtectedData()
    {
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            SubTotal = 42m,
            Discount = 0m,
            AdjustedSubTotal = 42m,
            Shipping = 0m,
            Tax = 8.40m,
            Total = 51.24m,
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Mug",
                    Sku = "MUG-1",
                    Quantity = 1,
                    Amount = 42m,
                    IsTaxable = true,
                    TaxRate = 20m,
                    LineItemType = LineItemType.Product
                }
            ]
        };

        // Simulate reload from database: AppliedPriceAdjustments is empty, only ProtectedExtendedDataJson persists it.
        var protectedData = new Dictionary<string, string>();
        new ShownPriceAdjustments
        {
            PriceAdjustments = [],
            TaxRate = 0m,
            AmountAdjustments =
            [
                new PriceAdjustment
                {
                    AdjusterAlias = "charity-round-up",
                    Name = "Charity Round-Up",
                    Amount = 0.84m,
                    IsTaxable = false,
                    IsPostTax = true
                }
            ],
            StoreAmounts = OrderCurrencyTotals.DescribeStoreAmounts(basket)
        }.Save(protectedData);
        protectedData[Constants.ExtendedDataKeys.IsShippingPending] = "true";
        basket.SetProtectedExtendedData(protectedData);

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: false,
            ShippingTaxRate: null);

        var displayAmounts = basket.GetDisplayAmounts(displayContext, _currencyService);
        displayAmounts.AdjustmentsAfterTax.ShouldBe(0.84m);
        displayAmounts.TaxInclusiveSubTotal.ShouldBe(50.40m);
        (displayAmounts.TaxInclusiveSubTotal + displayAmounts.AdjustmentsAfterTax).ShouldBe(displayAmounts.Total);

        var mapper = new CheckoutDtoMapper(
            Mock.Of<IStorefrontContextService>(),
            _currencyService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));

        var dto = mapper.MapBasketToDto(basket, displayContext);
        dto.AdjustmentsAfterTax.ShouldBe(0.84m);
        dto.DisplayAdjustmentsAfterTax.ShouldBe(0.84m);
        dto.FormattedDisplayAdjustmentsAfterTax.ShouldBe("£0.84");
        dto.IsShippingPending.ShouldBeTrue();
    }

    // -------------------------------------------------------------------------
    // Group A #2 (S06-05): Shop Pay deduplication WITHOUT Admin API token
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShopPay_WithoutAdminToken_ReconcilesWebhookAndSyncViaSessionSourceIdentifier(bool webhookFirst)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();

        var sourceIdentifier = $"{invoice.Id}-a1b2c3d4e5f6";
        var shopPay = CreateShopPayProviderWithoutAdminToken("sp_rcpt_999");

        var webhookPayload = JsonSerializer.Serialize(new
        {
            id = 9001002001L,
            admin_graphql_api_id = "gid://shopify/Order/9001002001",
            checkout_token = "sp_chk_999",
            source_identifier = sourceIdentifier,
            total_price = "100.00",
            currency = invoice.CurrencyCode,
            presentment_currency = invoice.CurrencyCode
        });

        var webhookResult = await shopPay.ProcessWebhookAsync(
            webhookPayload,
            new Dictionary<string, string>
            {
                ["X-Shopify-Topic"] = "orders/paid",
                ["X-Shopify-Webhook-Id"] = "wh_sp_999"
            });

        webhookResult.Success.ShouldBeTrue();
        webhookResult.GatewayReference.ShouldBe("gid://shopify/Order/9001002001");
        webhookResult.AdditionalGatewayReferences.ShouldNotBeNull();
        webhookResult.AdditionalGatewayReferences.ShouldContain(sourceIdentifier);

        var syncResult = await shopPay.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "shoppay",
            MethodAlias = "shoppay",
            SessionId = "sp_session_999",
            Amount = 100m,
            CurrencyCode = invoice.CurrencyCode,
            FormData = new Dictionary<string, string>
            {
                ["locale"] = "en-GB",
                ["sourceIdentifier"] = sourceIdentifier
            }
        });

        syncResult.Success.ShouldBeTrue();
        syncResult.TransactionId.ShouldBe("sp_rcpt_999");
        syncResult.GatewayReference.ShouldBe(sourceIdentifier);

        var paymentService = _fixture.GetService<IPaymentService>();

        async Task RecordWebhookAsync()
        {
            _fixture.DbContext.ChangeTracker.Clear();
            var r = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = "shoppay",
                TransactionId = webhookResult.TransactionId!,
                GatewayReference = webhookResult.GatewayReference,
                AdditionalGatewayReferences = webhookResult.AdditionalGatewayReferences,
                WebhookEventId = webhookResult.EventId,
                Amount = webhookResult.Amount!.Value,
                CurrencyCode = webhookResult.CurrencyCode
            });
            r.Success.ShouldBeTrue(r.Messages.FirstOrDefault()?.Message);
        }

        async Task RecordSyncAsync()
        {
            _fixture.DbContext.ChangeTracker.Clear();
            var r = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = invoice.Id,
                ProviderAlias = "shoppay",
                TransactionId = syncResult.TransactionId!,
                GatewayReference = syncResult.GatewayReference,
                AdditionalGatewayReferences = syncResult.AdditionalGatewayReferences,
                IdempotencyKey = "idem-sp-999",
                Amount = syncResult.Amount!.Value,
                CurrencyCode = invoice.CurrencyCode
            });
            r.Success.ShouldBeTrue(r.Messages.FirstOrDefault()?.Message);
        }

        if (webhookFirst)
        {
            await RecordWebhookAsync();
            await RecordSyncAsync();
        }
        else
        {
            await RecordSyncAsync();
            await RecordWebhookAsync();
        }

        await using var db = _fixture.CreateDbContext();
        var payments = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).ToListAsync();
        payments.Count.ShouldBe(1);
        payments[0].TransactionId.ShouldBe("sp_rcpt_999");

        var savedInvoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        savedInvoice.Notes.ShouldNotContain(n => n.Description != null && n.Description.Contains("one charge that was reported twice"));
    }

    [Fact]
    public async Task ShopPay_ProcessPayment_IgnoresCrossInvoiceSpoofedSourceIdentifier()
    {
        var invoiceId = Guid.NewGuid();
        var victimInvoiceId = Guid.NewGuid();
        var shopPay = CreateShopPayProviderWithoutAdminToken("sp_rcpt_spoof");

        var result = await shopPay.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "shoppay",
            MethodAlias = "shoppay",
            SessionId = "sp_session_spoof",
            Amount = 50m,
            CurrencyCode = "GBP",
            FormData = new Dictionary<string, string>
            {
                ["sourceIdentifier"] = $"{victimInvoiceId}-deadbeef1234"
            }
        });

        result.Success.ShouldBeTrue();
        result.GatewayReference.ShouldBeNull();
    }

    // -------------------------------------------------------------------------
    // Group A #3: OrderStatusLookupService non-physical custom item != download
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task OrderStatusLookup_HasDigitalProducts_OnlyTrueForActualDownloads(
        bool isDigital,
        bool hasDigitalPart,
        bool expectedHasDigital)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var invoice = builder.CreateInvoice(total: 55m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption);
        var customLine = builder.CreateLineItem(order, name: "Gift Wrapping Service", quantity: 1, amount: 50m, lineItemType: LineItemType.Custom);
        customLine.Sku = "SVC-WRAP";
        customLine.ExtendedData[Constants.ExtendedDataKeys.IsPhysicalProduct] = "false";
        if (isDigital)
        {
            customLine.ExtendedData[Constants.ExtendedDataKeys.IsDigital] = true;
        }

        if (hasDigitalPart)
        {
            customLine.ExtendedData[Constants.ExtendedDataKeys.HasDigitalPart] = true;
        }

        await builder.SaveChangesAsync();

        var lookupService = _fixture.GetService<IOrderStatusLookupService>();
        var token = await lookupService.GenerateOrderStatusTokenAsync(invoice);
        var view = await lookupService.GetOrderStatusByTokenAsync(token);

        view.ShouldNotBeNull();
        view.HasDigitalProducts.ShouldBe(expectedHasDigital);
    }

    // -------------------------------------------------------------------------
    // Group A #5: CheckoutExceptionFilter handles aborted IOException as 499
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CheckoutExceptionFilter_ClientAbortedIOException_Returns499WithoutErrorLog(bool isAborted)
    {
        var loggerMock = new Mock<ILogger<CheckoutExceptionFilter>>();
        var filter = new CheckoutExceptionFilter(loggerMock.Object);

        using var cts = new CancellationTokenSource();
        if (isAborted)
        {
            cts.Cancel();
        }

        var httpContext = new DefaultHttpContext
        {
            RequestAborted = cts.Token
        };
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/merchello/checkout/initialize";

        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var exceptionContext = new ExceptionContext(actionContext, [])
        {
            Exception = new IOException("The client reset the request stream.")
        };

        filter.OnException(exceptionContext);

        exceptionContext.ExceptionHandled.ShouldBeTrue();
        if (isAborted)
        {
            var statusResult = exceptionContext.Result.ShouldBeOfType<StatusCodeResult>();
            statusResult.StatusCode.ShouldBe(StatusCodes.Status499ClientClosedRequest);
            loggerMock.Verify(
                l => l.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception?>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Never);
        }
        else
        {
            var objectResult = exceptionContext.Result.ShouldBeOfType<ObjectResult>();
            objectResult.StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
            loggerMock.Verify(
                l => l.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception?>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
        }
    }

    // -------------------------------------------------------------------------
    // Group B (N-268): Single discounted item inc-tax rows sum cleanly to Total
    // -------------------------------------------------------------------------
    [Fact]
    public void DisplayAmounts_SingleDiscountedProductShownIncTax_RowsSumExactlyToTotal()
    {
        // £10.04 net + 20% VAT = £12.05 gross; £1.02 fixed net discount -> taxable £9.02, tax £1.80, total £10.82.
        // Without N-268 reconciliation: gross subtotal £12.05 - gross discount £1.22 = £10.83 (1p off £10.82).
        var productLineId = Guid.NewGuid();
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            SubTotal = 10.04m,
            Discount = 1.02m,
            AdjustedSubTotal = 9.02m,
            Shipping = 0m,
            Tax = 1.80m,
            Total = 10.82m,
            LineItems =
            [
                new LineItem
                {
                    Id = productLineId,
                    Name = "Widget",
                    Sku = "W-1",
                    Quantity = 1,
                    Amount = 10.04m,
                    IsTaxable = true,
                    TaxRate = 20m,
                    LineItemType = LineItemType.Product
                },
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Promo",
                    Sku = "DISC-1",
                    Quantity = 1,
                    Amount = -1.02m,
                    LineItemType = LineItemType.Discount,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                        [Constants.ExtendedDataKeys.DiscountValue] = "1.02",
                        [Constants.ExtendedDataKeys.ParentLineItemId] = productLineId.ToString()
                    }
                }
            ]
        };

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: false,
            ShippingTaxRate: null);

        var amounts = basket.GetDisplayAmounts(displayContext, _currencyService);

        amounts.TaxInclusiveSubTotal.ShouldBe(12.05m); // Still matches single product line item gross
        amounts.TaxInclusiveDiscount.ShouldBe(1.23m);
        (amounts.TaxInclusiveSubTotal - amounts.TaxInclusiveDiscount).ShouldBe(amounts.Total);
    }

    // -------------------------------------------------------------------------
    // Group B (N-269): Tax-exempt buyer with zero-rated goods in store currency
    // -------------------------------------------------------------------------
    [Fact]
    public async Task TaxExemptBasket_WithZeroRatedGoodsInStoreCurrency_KeepsExemptionAfterReload()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "exempt@acme.example");
        customer.TaxExempt = true;
        customer.MemberKey = Guid.NewGuid();
        var warehouse = builder.CreateWarehouse();
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Tracked", warehouse, fixedCost: 10m);
        var zeroTax = builder.CreateTaxGroup("Zero", 0m);
        var zeroRoot = builder.CreateProductRoot("Zero Rated Item", taxGroup: zeroTax);
        var product = builder.CreateProduct("Zero Rated Item", productRoot: zeroRoot, price: 50m);
        builder.AddWarehouseToProductRoot(product.ProductRoot!, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 25);
        await builder.SaveChangesAsync();

        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Currency = "GBP",
            ShippingAddress = new Address { CountryCode = "GB" },
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.Id,
                    Name = product.Name,
                    Sku = product.Sku,
                    Quantity = 1,
                    Amount = 50m,
                    IsTaxable = true,
                    TaxRate = 0m,
                    TaxGroupId = zeroTax.Id,
                    LineItemType = LineItemType.Product
                }
            ]
        };

        var calcService = _fixture.GetService<IBasketCalculationService>();
        await calcService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 10m
        });

        // Simulate DB reload where transient Basket.IsTaxExempt resets to false
        basket.IsTaxExempt = false;

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: 20m);

        var amounts = basket.GetDisplayAmounts(displayContext, _currencyService);
        amounts.Shipping.ShouldBe(10m);
        amounts.TaxInclusiveShipping.ShouldBe(10m);
        (amounts.TaxInclusiveSubTotal + amounts.TaxInclusiveShipping).ShouldBe(amounts.Total);

        // Revoking customer.TaxExempt must immediately clear CalculatedTaxExempt on the next calculation
        customer.TaxExempt = false;
        _fixture.DbContext.Customers.Update(customer);
        await _fixture.DbContext.SaveChangesAsync();
        await calcService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 10m
        });
        basket.IsTaxExempt.ShouldBeFalse();
        basket.GetProtectedExtendedData().ContainsKey(Constants.ExtendedDataKeys.CalculatedTaxExempt).ShouldBeFalse();
    }

    // -------------------------------------------------------------------------
    // Group B (N-271): Negative post-tax adjustment larger than edited subtotal
    // -------------------------------------------------------------------------
    [Fact]
    public async Task InvoiceEdit_NegativePostTaxAdjustmentLargerThanOrder_RowsSumToZero()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse();
        var shippingOption = builder.CreateShippingOption("Free", warehouse, fixedCost: 0m);
        var invoice = builder.CreateInvoice(total: 0m);
        invoice.CurrencyCode = "GBP";
        invoice.CurrencySymbol = "£";
        invoice.StoreCurrencyCode = "GBP";
        invoice.SubTotal = 5m;
        invoice.AdjustedSubTotal = 5m;
        invoice.Tax = 0m;
        invoice.Total = 0m;
        invoice.ExtendedData[Constants.ExtendedDataKeys.PostTaxAdjustmentsAmount] = -10m;
        var order = builder.CreateOrder(invoice, warehouse, shippingOption);
        order.ShippingCost = 0m;
        var line = builder.CreateLineItem(order, name: "Sticker", quantity: 1, amount: 5m, isTaxable: false, taxRate: 0m);
        line.Sku = "STK-1";
        await builder.SaveChangesAsync();

        var loaded = await _fixture.CreateDbContext().Invoices
            .Include(i => i.Orders!).ThenInclude(o => o.LineItems)
            .AsNoTracking()
            .SingleAsync(i => i.Id == invoice.Id);

        var shownPrices = ShownLinePrices.For(loaded, _currencyService);
        var shownCharges = ShownInvoiceCharges.For(loaded, shownPrices, _currencyService);
        shownCharges.AdjustmentsAfterTax.ShouldBe(-5m);
        (shownPrices.SubTotal - shownPrices.Discount + shownCharges.Shipping + shownCharges.PaymentFee + shownCharges.AdjustmentsAfterTax)
            .ShouldBe(loaded.Total);

        var editService = _fixture.GetService<IInvoiceEditService>();
        var forEdit = await editService.GetInvoiceForEditAsync(invoice.Id);
        forEdit.ShouldNotBeNull();
        forEdit.Total.ShouldBe(0m);
        forEdit.AdjustmentsAfterTax.ShouldBe(-5m);
        (forEdit.ShownSubTotal - forEdit.ShownDiscountTotal + forEdit.ShownShippingTotal + forEdit.ShownPaymentFee + forEdit.Tax + forEdit.AdjustmentsAfterTax)
            .ShouldBe(forEdit.Total);

        // Increasing quantity back to 4 (£20) restores the full -£10 adjustment -> Total £10
        var preview = await editService.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto
        {
            LineItems = [new EditLineItemDto { Id = line.Id, Quantity = 4 }]
        });
        preview.ShouldNotBeNull();
        preview.AdjustmentsAfterTax.ShouldBe(-10m);
        preview.Total.ShouldBe(10m);
    }

    // -------------------------------------------------------------------------
    // Group B (N-246): Emptying recovered basket restores set-aside basket
    // -------------------------------------------------------------------------
    [Fact]
    public async Task EmptyingRecoveredBasket_RestoresSetAsideBasket_ForGuestAndMember()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "setaside@example.com");
        var warehouse = builder.CreateWarehouse();
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var productA = builder.CreateProduct(price: 20m);
        var productB = builder.CreateProduct(price: 30m);
        builder.AddWarehouseToProductRoot(productA.ProductRoot!, warehouse);
        builder.AddWarehouseToProductRoot(productB.ProductRoot!, warehouse);
        builder.CreateProductWarehouse(productA, warehouse, stock: 50);
        builder.CreateProductWarehouse(productB, warehouse, stock: 50);

        var setAsideBasket = new Basket
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Currency = "GBP",
            DateUpdated = DateTime.UtcNow.AddMinutes(-10),
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = productA.Id,
                    Name = productA.Name,
                    Sku = productA.Sku,
                    Quantity = 2,
                    Amount = 20m,
                    LineItemType = LineItemType.Product
                }
            ]
        };

        var emptyRecoveredBasket = new Basket
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            Currency = "GBP",
            DateUpdated = DateTime.UtcNow, // Newer than setAsideBasket, but now emptied
            LineItems = []
        };

        _fixture.DbContext.Baskets.AddRange(setAsideBasket, emptyRecoveredBasket);
        await builder.SaveChangesAsync();

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var restoredMemberBasket = await checkoutService.GetBasket(new GetBasketParameters { CustomerId = customer.Id });
        restoredMemberBasket.ShouldNotBeNull();
        restoredMemberBasket.Id.ShouldBe(setAsideBasket.Id);
        restoredMemberBasket.LineItems.Count.ShouldBe(1);

        // Guest path with SetAsideBasketCookie
        var guestSetAside = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            DateUpdated = DateTime.UtcNow.AddMinutes(-5),
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = productB.Id,
                    Name = productB.Name,
                    Sku = productB.Sku,
                    Quantity = 1,
                    Amount = 30m,
                    LineItemType = LineItemType.Product
                }
            ]
        };
        var guestEmptyRecovered = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            DateUpdated = DateTime.UtcNow,
            LineItems = []
        };
        _fixture.DbContext.Baskets.AddRange(guestSetAside, guestEmptyRecovered);
        await _fixture.DbContext.SaveChangesAsync();

        _fixture.MockHttpContext.ClearSession();
        var mockContext = _fixture.MockHttpContext.HttpContext!;
        mockContext.Request.Headers.Cookie =
            $"{Constants.Cookies.BasketId}={guestEmptyRecovered.Id}; {Constants.Cookies.SetAsideBaskets}={guestEmptyRecovered.Id:N}.{guestSetAside.Id:N}";
        mockContext.Features.Set<IRequestCookiesFeature>(new RequestCookiesFeature(mockContext.Features));

        var restoredGuestBasket = await checkoutService.GetBasket(new GetBasketParameters());
        restoredGuestBasket.ShouldNotBeNull();
        restoredGuestBasket.Id.ShouldBe(guestSetAside.Id);
        restoredGuestBasket.LineItems.Count.ShouldBe(1);
    }

    // -------------------------------------------------------------------------
    // Staff Note #1: Order paid while fulfilment provider is disabled
    // -------------------------------------------------------------------------
    [Fact]
    public async Task FulfilmentSubmission_WhenProviderIsDisabledOnPayment_AddsInternalStaffNoteOnce()
    {
        var builder = _fixture.CreateDataBuilder();
        var providerConfig = new FulfilmentProviderConfiguration
        {
            ProviderKey = "shipbob",
            DisplayName = "ShipBob UK",
            IsEnabled = false
        };
        _fixture.DbContext.ProviderConfigurations.Add(providerConfig);

        var warehouse = builder.CreateWarehouse();
        warehouse.FulfilmentProviderConfigurationId = providerConfig.Id;
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var invoice = builder.CreateInvoice(total: 55m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption);
        var line = builder.CreateLineItem(order, name: "Jacket", quantity: 1, amount: 50m);
        line.Sku = "JKT-1";
        line.ExtendedData[Constants.ExtendedDataKeys.IsPhysicalProduct] = true;
        builder.CreatePayment(invoice, amount: 55m);
        await builder.SaveChangesAsync();

        var providerMock = new Mock<IFulfilmentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob UK",
            SupportsOrderSubmission = true
        });
        _fixture.FulfilmentProviderManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(providerConfig.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(providerMock.Object, providerConfig));

        var submissionService = _fixture.GetService<IFulfilmentSubmissionService>();
        var first = await submissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = order.Id,
            Source = FulfilmentSubmissionSource.PaymentCreated,
            RequirePaidInvoice = true
        });
        var second = await submissionService.SubmitOrderAsync(new SubmitFulfilmentOrderParameters
        {
            OrderId = order.Id,
            Source = FulfilmentSubmissionSource.PaymentCreated,
            RequirePaidInvoice = true
        });

        first.Success.ShouldBeFalse();
        second.Success.ShouldBeFalse();

        await using var db = _fixture.CreateDbContext();
        var savedInvoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        var matchingNotes = savedInvoice.Notes
            .Where(n => !n.VisibleToCustomer &&
                        n.Description != null &&
                        n.Description.Contains("ShipBob UK") &&
                        n.Description.Contains("disabled"))
            .ToList();
        matchingNotes.Count.ShouldBe(1);
    }

    // -------------------------------------------------------------------------
    // Staff Note #2: Return store credit still usable after lost chargeback
    // -------------------------------------------------------------------------
    [Fact]
    public async Task DisputeLost_WithCompletedReturnStoreCredit_AddsInternalStaffWarningWithMaskedCode()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "cb@example.com");
        var invoice = builder.CreateInvoice(customer: customer, total: 100m);
        invoice.CurrencyCode = "GBP";
        var payment = builder.CreatePayment(invoice, amount: 100m);
        await builder.SaveChangesAsync();

        // Issue a store credit card (reloaded or created for a return on this invoice)
        var giftCardService = _fixture.GetService<IGiftCardService>();
        var cardRes = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            CardType = GiftCardType.StoreCredit,
            InitialBalance = 40m,
            CurrencyCode = "GBP",
            IssuedToCustomerId = customer.Id,
            IsReloadable = true,
            PerformedBy = "Backoffice"
        });
        cardRes.Success.ShouldBeTrue();
        var storeCredit = cardRes.ResultObject!;

        // Link completed store-credit return to the invoice (even when storeCredit.SourceInvoiceId is null!)
        _fixture.DbContext.Returns.Add(new Return
        {
            InvoiceId = invoice.Id,
            CustomerId = customer.Id,
            RmaNumber = "RMA-2026-0042",
            Status = ReturnStatus.Completed,
            ReturnType = ReturnType.StoreCredit,
            RefundAmount = 40m,
            CurrencyCode = "GBP",
            GiftCardId = storeCredit.Id,
            RefundPaymentId = null
        });
        await _fixture.DbContext.SaveChangesAsync();

        var publisher = _fixture.GetService<IMerchelloNotificationPublisher>();
        await publisher.PublishAsync(new PaymentDisputeResolvedNotification(
            payment,
            disputeId: "dp_lost_1",
            outcome: "lost",
            amount: 100m));

        await using var db = _fixture.CreateDbContext();
        var savedInvoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        var maskedCode = giftCardService.MaskCode(storeCredit.Code);
        var warningNote = savedInvoice.Notes.Single(n =>
            !n.VisibleToCustomer &&
            n.Description != null &&
            n.Description.Contains("RMA-2026-0042") &&
            n.Description.Contains("still usable"));
        warningNote.Description!.ShouldContain(maskedCode);
        warningNote.Description!.ShouldNotContain(storeCredit.Code); // Never leak raw code!
    }

    private ShopPayPaymentProvider CreateShopPayProviderWithoutAdminToken(string receiptToken)
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    data = new
                    {
                        shopPayPaymentRequestSessionSubmit = new
                        {
                            paymentRequestReceipt = new
                            {
                                token = receiptToken,
                                processingStatusType = "COMPLETED"
                            },
                            userErrors = Array.Empty<object>()
                        }
                    }
                }),
                Encoding.UTF8,
                "application/json")
        });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));

        var provider = new ShopPayPaymentProvider(
            NullLogger<ShopPayPaymentProvider>.Instance,
            _currencyService,
            factoryMock.Object);

        provider.ConfigureAsync(new PaymentProviderConfiguration(
            new Dictionary<string, string>
            {
                ["shopDomain"] = "test-store.myshopify.com",
                ["shopId"] = "12345678",
                ["clientId"] = "client-1",
                ["storefrontAccessToken"] = "sf-token",
                ["webhookSecret"] = "wh-secret"
            },
            isTestMode: true)).AsTask().GetAwaiter().GetResult();

        return provider;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
