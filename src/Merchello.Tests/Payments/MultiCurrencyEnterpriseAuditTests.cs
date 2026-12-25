using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Braintree;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Enterprise multi-currency regression tests covering payment validation, settlement backfill,
/// provider currency/minor-unit rules, abandoned checkout stats, protocol FX fallback,
/// upsell store-currency evaluation, and customer statement credit limits.
/// </summary>
[Collection("Integration Tests")]
public class MultiCurrencyEnterpriseAuditTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _paymentService;
    private readonly ICurrencyService _currencyService;
    private readonly IAbandonedCheckoutService _abandonedCheckoutService;
    private readonly IStatementService _statementService;
    private readonly ICheckoutProtocolStateService _protocolStateService;

    public MultiCurrencyEnterpriseAuditTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _paymentService = fixture.GetService<IPaymentService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _abandonedCheckoutService = fixture.GetService<IAbandonedCheckoutService>();
        _statementService = new StatementService(
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _paymentService,
            _currencyService,
            new Mock<IPdfService>().Object,
            fixture.GetService<IOptions<MerchelloSettings>>());
        _protocolStateService = fixture.GetService<ICheckoutProtocolStateService>();
    }

    #region PaymentService Currency Safety, Settlement Backfill & Status

    [Fact]
    public async Task RecordPaymentAsync_WhenCurrencyMismatchesInvoice_FailsClosed()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 80m);
        invoice.CurrencyCode = "GBP";
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = 1.25m;
        invoice.TotalInStoreCurrency = 100m;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = $"pi_mismatch_{Guid.NewGuid():N}",
            Amount = 80m,
            CurrencyCode = "EUR"
        });

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message!.Contains("EUR") && m.Message.Contains("GBP"));
    }

    [Fact]
    public async Task RecordPaymentAsync_OnDuplicateTransactionId_BackfillsSettlementAndRiskFields()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 80m);
        invoice.CurrencyCode = "GBP";
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = 1.25m;
        invoice.TotalInStoreCurrency = 100m;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var txId = $"pi_dup_{Guid.NewGuid():N}";

        // First write (e.g., synchronous checkout return before Stripe balance_transaction settles)
        var initial = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = txId,
            Amount = 80m,
            CurrencyCode = "GBP"
        });
        initial.Success.ShouldBeTrue();
        initial.ResultObject!.SettlementAmount.ShouldBeNull();

        // Second write (e.g., webhook carrying actual gateway settlement + risk metadata)
        var webhook = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = txId,
            Amount = 80m,
            CurrencyCode = "GBP",
            SettlementCurrencyCode = "USD",
            SettlementExchangeRate = 1.265m,
            SettlementAmount = 101.20m,
            SettlementExchangeRateSource = "stripe",
            RiskScore = 12m,
            RiskScoreSource = "stripe"
        });

        webhook.Success.ShouldBeTrue();
        webhook.ResultObject!.Id.ShouldBe(initial.ResultObject.Id);
        webhook.ResultObject.SettlementCurrencyCode.ShouldBe("USD");
        webhook.ResultObject.SettlementExchangeRate.ShouldBe(1.265m);
        webhook.ResultObject.SettlementAmount.ShouldBe(101.20m);
        webhook.ResultObject.SettlementExchangeRateSource.ShouldBe("stripe");
        webhook.ResultObject.RiskScore.ShouldBe(12m);
        webhook.ResultObject.RiskScoreSource.ShouldBe("stripe");
    }

    [Fact]
    public void CalculatePaymentStatus_WhenForeignPaymentLacksAmountInStoreCurrency_DoesNotSumRawForeignUnits()
    {
        // JPY invoice: ¥15,000 JPY = $100 USD; legacy payment missing AmountInStoreCurrency
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            Amount = 15000m,
            CurrencyCode = "JPY",
            AmountInStoreCurrency = null,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true
        };

        // Case 1: With InvoiceTotalInStoreCurrency available, derives store amount proportionally ($100, NOT $15,000!)
        var derived = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = [payment],
            InvoiceTotal = 15000m,
            CurrencyCode = "JPY",
            InvoiceTotalInStoreCurrency = 100m,
            StoreCurrencyCode = "USD"
        });

        derived.Status.ShouldBe(InvoicePaymentStatus.Paid);
        derived.TotalPaidInStoreCurrency.ShouldBe(100m);
        derived.BalanceDueInStoreCurrency.ShouldBe(0m);

        // Case 2: Without InvoiceTotalInStoreCurrency, leaves store totals null rather than reporting $15,000 USD
        var unavailable = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = [payment],
            InvoiceTotal = 15000m,
            CurrencyCode = "JPY",
            InvoiceTotalInStoreCurrency = null,
            StoreCurrencyCode = "USD"
        });

        unavailable.TotalPaidInStoreCurrency.ShouldBeNull();
        unavailable.NetPaymentInStoreCurrency.ShouldBeNull();
        unavailable.BalanceDueInStoreCurrency.ShouldBeNull();
    }

    [Theory]
    [InlineData("JPY", "15000", "1500.6", "1501")]
    [InlineData("KWD", "50.000", "12.3456", "12.346")]
    public async Task RecordManualRefundAsync_HonorsZeroAndThreeDecimalCurrencies(
        string currencyCode,
        string invoiceTotalText,
        string requestedRefundText,
        string expectedRoundedRefundText)
    {
        var invoiceTotal = decimal.Parse(invoiceTotalText, CultureInfo.InvariantCulture);
        var requestedRefund = decimal.Parse(requestedRefundText, CultureInfo.InvariantCulture);
        var expectedRoundedRefund = decimal.Parse(expectedRoundedRefundText, CultureInfo.InvariantCulture);

        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: invoiceTotal);
        invoice.CurrencyCode = currencyCode;
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = currencyCode == "JPY" ? 0.01m : 3.25m;
        invoice.TotalInStoreCurrency = _currencyService.Round(invoiceTotal * invoice.PricingExchangeRate.Value, "USD");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paid = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"man_{currencyCode}_{Guid.NewGuid():N}",
            Amount = invoiceTotal,
            CurrencyCode = currencyCode
        });
        paid.Success.ShouldBeTrue();

        var refund = await _paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = paid.ResultObject!.Id,
            Amount = requestedRefund,
            Reason = "Currency precision test"
        });

        refund.Success.ShouldBeTrue();
        refund.ResultObject!.Amount.ShouldBe(-expectedRoundedRefund);
        refund.ResultObject.CurrencyCode.ShouldBe(currencyCode);
    }

    #endregion

    #region Provider Currency & Minor-Unit Rules

    [Fact]
    public void StripePaymentProvider_ConvertStripeAmounts_HonorsZeroTwoThreeDecimalAndSpecialCurrencies()
    {
        var provider = new StripePaymentProvider(
            _currencyService,
            NullLogger<StripePaymentProvider>.Instance);

        // Standard 2-decimal
        provider.ConvertToStripeAmount(19.99m, "USD").ShouldBe(1999L);
        provider.ConvertFromStripeAmount(1999L, "USD").ShouldBe(19.99m);

        // Zero-decimal
        provider.ConvertToStripeAmount(1500m, "JPY").ShouldBe(1500L);
        provider.ConvertFromStripeAmount(1500L, "JPY").ShouldBe(1500m);

        // Stripe special 2-decimal whole-unit currencies (UGX, ISK): whole units * 100
        provider.ConvertToStripeAmount(500m, "UGX").ShouldBe(50000L);
        provider.ConvertFromStripeAmount(50000L, "UGX").ShouldBe(500m);
        provider.ConvertToStripeAmount(1250m, "ISK").ShouldBe(125000L);
        provider.ConvertFromStripeAmount(125000L, "ISK").ShouldBe(1250m);

        // Stripe 3-decimal currencies (KWD, BHD): minor units rounded to nearest 10
        provider.ConvertToStripeAmount(12.346m, "KWD").ShouldBe(12350L);
        provider.ConvertToStripeAmount(12.344m, "KWD").ShouldBe(12340L);
        provider.ConvertFromStripeAmount(12350L, "KWD").ShouldBe(12.350m);
    }

    [Theory]
    [InlineData("USD", "10.5", "10.50")]
    [InlineData("GBP", "99.995", "100.00")]
    [InlineData("JPY", "1500.4", "1500")]
    [InlineData("HUF", "2499.6", "2500")]
    [InlineData("TWD", "1200.2", "1200")]
    public void PayPalPaymentProvider_FormatPayPalAmount_HonorsPayPalZeroDecimalCurrencies(
        string currencyCode,
        string amountText,
        string expected)
    {
        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);
        var provider = new PayPalPaymentProvider(
            new Mock<IHttpClientFactory>().Object,
            _currencyService);

        provider.FormatPayPalAmount(amount, currencyCode).ShouldBe(expected);
    }

    [Fact]
    public async Task BraintreePaymentProvider_MerchantAccountRoutingByCurrency_RoutesAndFailsClosed()
    {
        var provider = new BraintreePaymentProvider(
            NullLogger<BraintreePaymentProvider>.Instance,
            _currencyService);

        var config = new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "test-merchant",
            ["publicKey"] = "test-public",
            ["privateKey"] = "test-private",
            ["merchantAccountId"] = "default-usd-acct",
            ["merchantAccountIdsByCurrency"] = """{"USD":"acct-usd","EUR":"acct-eur","GBP":"acct-gbp"}"""
        });

        await provider.ConfigureAsync(config);

        provider.ResolveMerchantAccountId("EUR", out var eurErr).ShouldBe("acct-eur");
        eurErr.ShouldBeNull();

        provider.ResolveMerchantAccountId("gbp", out var gbpErr).ShouldBe("acct-gbp");
        gbpErr.ShouldBeNull();

        // Unmapped currency must fail closed when multi-currency map is configured
        provider.ResolveMerchantAccountId("JPY", out var jpyErr).ShouldBeNull();
        jpyErr.ShouldNotBeNullOrWhiteSpace();
        jpyErr.ShouldContain("JPY");

        // Without a currency nobody knows which account is right, for example in the webhook of a local payment
        provider.ResolveMerchantAccountId(null, out var missingErr).ShouldBeNull();
        missingErr.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task BraintreePaymentProvider_WithoutAccountsByCurrency_UsesTheOneAccount()
    {
        var provider = new BraintreePaymentProvider(NullLogger<BraintreePaymentProvider>.Instance, _currencyService);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "test-merchant",
            ["publicKey"] = "test-public",
            ["privateKey"] = "test-private",
            ["merchantAccountId"] = "default-usd-acct"
        }));

        provider.ResolveMerchantAccountId(null, out var error).ShouldBe("default-usd-acct");
        error.ShouldBeNull();
    }

    [Fact]
    public async Task WorldPayPaymentProvider_PartialCaptureRequiresCurrency_AndWebhookParsesExponent()
    {
        var httpClientFactoryMock = new Mock<IHttpClientFactory>();
        var provider = new WorldPayPaymentProvider(
            NullLogger<WorldPayPaymentProvider>.Instance,
            _currencyService,
            httpClientFactoryMock.Object);

        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["serviceKey"] = "svc-key",
            ["clientKey"] = "cli-key",
            ["merchantEntity"] = "default",
            ["merchantId"] = "mid-1"
        }));

        // Partial capture without currency must fail closed
        var captureWithoutCurrency = await provider.CapturePaymentAsync("tx-123", amount: 25m, currencyCode: null);
        captureWithoutCurrency.Success.ShouldBeFalse();
        captureWithoutCurrency.ErrorMessage!.ShouldContain("Currency code is required");

        // Webhook with exponent=0 (JPY)
        var invoiceId = Guid.NewGuid();
        var jpyPayload = JsonSerializer.Serialize(new
        {
            eventId = "evt-jpy-1",
            eventType = "sentForSettlement",
            eventTimestamp = "2026-01-01T00:00:00Z",
            eventDetails = new
            {
                transactionReference = invoiceId.ToString(),
                amount = new { value = 15000L, currencyCode = "JPY", exponent = 0 }
            }
        });

        var jpyWebhook = await provider.ProcessWebhookAsync(jpyPayload, new Dictionary<string, string>());
        jpyWebhook.Success.ShouldBeTrue();
        jpyWebhook.Amount.ShouldBe(15000m);
        jpyWebhook.CurrencyCode.ShouldBe("JPY");

        // Webhook with exponent=3 (KWD)
        var kwdPayload = JsonSerializer.Serialize(new
        {
            eventId = "evt-kwd-1",
            eventType = "authorized",
            eventTimestamp = "2026-01-01T00:00:00Z",
            eventDetails = new
            {
                transactionReference = invoiceId.ToString(),
                amount = new { value = 12350L, currencyCode = "KWD", exponent = 3 }
            }
        });

        var kwdWebhook = await provider.ProcessWebhookAsync(kwdPayload, new Dictionary<string, string>());
        kwdWebhook.Success.ShouldBeTrue();
        kwdWebhook.Amount.ShouldBe(12.350m);
        kwdWebhook.CurrencyCode.ShouldBe("KWD");
    }

    #endregion

    #region Abandoned Checkouts, Protocol FX Fallback, Upsells & Statements

    [Fact]
    public async Task AbandonedCheckoutService_GetStats_SumsMixedCurrenciesInStoreCurrency()
    {
        var builder = _fixture.CreateDataBuilder();
        var basket1 = builder.CreateBasket(null, "USD", "$");
        var basket2 = builder.CreateBasket(null, "JPY", "¥");
        var basket3 = builder.CreateBasket(null, "GBP", "£");
        _fixture.DbContext.Baskets.AddRange(basket1, basket2, basket3);

        // 1 USD abandoned ($100), 1 JPY converted (¥15,000 = $100 store), 1 GBP recovered (£80 = $100 store)
        var abandonedAt = DateTime.UtcNow.AddHours(-2);
        _fixture.DbContext.AbandonedCheckouts.AddRange(
            new AbandonedCheckout
            {
                BasketId = basket1.Id,
                Email = "usd@test.com",
                Status = AbandonedCheckoutStatus.Abandoned,
                DateAbandoned = abandonedAt,
                CurrencyCode = "USD",
                BasketTotal = 100m,
                BasketTotalInStoreCurrency = 100m
            },
            new AbandonedCheckout
            {
                BasketId = basket2.Id,
                Email = "jpy@test.com",
                Status = AbandonedCheckoutStatus.Converted,
                DateAbandoned = abandonedAt,
                DateConverted = DateTime.UtcNow,
                CurrencyCode = "JPY",
                BasketTotal = 15000m,
                BasketTotalInStoreCurrency = 100m
            },
            new AbandonedCheckout
            {
                BasketId = basket3.Id,
                Email = "gbp@test.com",
                Status = AbandonedCheckoutStatus.Recovered,
                DateAbandoned = abandonedAt,
                DateRecovered = DateTime.UtcNow.AddHours(-1),
                CurrencyCode = "GBP",
                BasketTotal = 80m,
                BasketTotalInStoreCurrency = 100m
            });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var stats = await _abandonedCheckoutService.GetStatsAsync();

        stats.CurrencyCode.ShouldBe("USD");
        stats.TotalAbandoned.ShouldBe(3);
        stats.TotalConverted.ShouldBe(1);
        stats.TotalValueAbandoned.ShouldBe(300m); // NOT 15,180!
        stats.TotalValueRecovered.ShouldBe(100m); // NOT 15,000!
    }

    [Fact]
    public async Task AbandonedCheckoutService_TrackCheckoutActivity_FallsBackCurrencyToStoreWhenFxMissing()
    {
        _fixture.SetExchangeRateUnavailable("USD", "CHF");
        _fixture.SetExchangeRateUnavailable("CHF", "USD");

        var builder = _fixture.CreateDataBuilder();
        // Basket claims CHF, but no CHF->USD exchange rate is seeded
        var basket = builder.CreateBasket(null, "CHF", "CHF");
        basket.SubTotal = 50m;
        basket.Total = 50m;
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();

        await _abandonedCheckoutService.TrackCheckoutActivityAsync(basket, "nofx@test.com");

        var tracked = await _abandonedCheckoutService.GetByBasketIdAsync(basket.Id);
        tracked.ShouldNotBeNull();
        tracked!.CurrencyCode.ShouldBe("USD");
        tracked.BasketTotal.ShouldBe(50m);
        tracked.BasketTotalInStoreCurrency.ShouldBe(50m);
    }

    [Fact]
    public async Task CheckoutProtocolStateService_WhenFxRateUnavailable_FallsBackSessionAndTotalsCurrencyToStore()
    {
        _fixture.SetExchangeRateUnavailable("USD", "CHF");
        _fixture.SetExchangeRateUnavailable("CHF", "USD");

        var builder = _fixture.CreateDataBuilder();
        // Basket has CHF currency, but no USD->CHF exchange rate exists
        var basket = builder.CreateBasket(null, "CHF", "CHF");
        basket.SubTotal = 100m;
        basket.Total = 100m;
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var state = await _protocolStateService.GetSessionStateAsync(new GetSessionStateParameters
        {
            BasketId = basket.Id
        });

        state.ShouldNotBeNull();
        state!.Currency.ShouldBe("USD");
        state.Totals.Currency.ShouldBe("USD");
        state.Totals.Total.ShouldBe(10000L);
    }

    [Fact]
    public async Task UpsellContextBuilder_ForMultiCurrencyInvoiceLineItem_UsesAmountInStoreCurrency()
    {
        var productId = Guid.NewGuid();
        var product = new Product
        {
            Id = productId,
            ProductRootId = Guid.NewGuid(),
            Sku = "SKU-FX",
            Price = 100m
        };

        var productServiceMock = new Mock<IProductService>();
        productServiceMock
            .Setup(x => x.GetVariantsByIds(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([product]);

        var builder = new UpsellContextBuilder(productServiceMock.Object);

        // Invoice line item in JPY (¥15,000) with store currency USD ($100)
        var invoiceLineItem = new LineItem
        {
            Id = Guid.NewGuid(),
            ProductId = productId,
            Sku = "SKU-FX",
            Quantity = 2,
            Amount = 15000m,
            AmountInStoreCurrency = 100m
        };

        var items = await builder.BuildLineItemsAsync([invoiceLineItem]);
        items.Count.ShouldBe(1);
        items[0].UnitPrice.ShouldBe(100m);
        items[0].Quantity.ShouldBe(2);
    }

    [Fact]
    public async Task StatementService_SingleForeignCurrencyCustomer_PreservesStoreCurrencyOnCreditLimit()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("gbp-account@example.com");
        customer.HasAccountTerms = true;
        customer.CreditLimit = 5000m; // Always configured in store currency (USD)

        var invoice = builder.CreateInvoice(total: 80m, customer: customer);
        invoice.CurrencyCode = "GBP";
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = 1.25m;
        invoice.TotalInStoreCurrency = 100m;

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var statement = await _statementService.GetStatementDataAsync(new GenerateStatementParameters
        {
            CustomerId = customer.Id
        });

        // Statement figures remain in customer's single invoice currency (GBP)
        statement.CurrencyCode.ShouldBe("GBP");
        statement.ClosingBalance.ShouldBe(80m);

        // Credit limit metadata explicitly declares store currency (USD), never GBP!
        statement.CreditLimit.ShouldBe(5000m);
        statement.CreditLimitCurrencyCode.ShouldBe("USD");
    }

    #endregion
}
