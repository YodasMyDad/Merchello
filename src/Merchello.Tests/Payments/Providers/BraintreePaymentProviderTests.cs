using System.Text;
using System.Xml;
using Braintree;
using Braintree.Exceptions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Braintree;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class BraintreePaymentProviderTests
{
    private readonly BraintreePaymentProvider _provider;

    public BraintreePaymentProviderTests()
    {
        var loggerMock = new Mock<ILogger<BraintreePaymentProvider>>();
        _provider = new BraintreePaymentProvider(loggerMock.Object);
    }

    [Fact]
    public void GetAvailablePaymentMethods_ReturnsAllMethods()
    {
        // Arrange - using _provider from constructor

        // Act
        var methods = _provider.GetAvailablePaymentMethods().ToList();

        // Assert - 9 methods: cards, paypal, applepay, googlepay, venmo, ideal, bancontact, eps, p24 (sepa removed)
        methods.Count.ShouldBe(9);

        // Verify Cards method
        var cards = methods.FirstOrDefault(m => m.Alias == "cards");
        cards.ShouldNotBeNull();
        cards!.DisplayName.ShouldBe("Credit/Debit Card");
        cards.ShowInCheckoutByDefault.ShouldBeTrue();

        // Verify PayPal method
        var paypal = methods.FirstOrDefault(m => m.Alias == "paypal");
        paypal.ShouldNotBeNull();
        paypal!.DisplayName.ShouldBe("PayPal");

        // Verify Apple Pay method
        var applePay = methods.FirstOrDefault(m => m.Alias == "applepay");
        applePay.ShouldNotBeNull();
        applePay!.DisplayName.ShouldBe("Apple Pay");
        applePay.IsExpressCheckout.ShouldBeTrue();

        // Verify Google Pay method
        var googlePay = methods.FirstOrDefault(m => m.Alias == "googlepay");
        googlePay.ShouldNotBeNull();
        googlePay!.DisplayName.ShouldBe("Google Pay");
        googlePay.IsExpressCheckout.ShouldBeTrue();

        // Verify Venmo method
        var venmo = methods.FirstOrDefault(m => m.Alias == "venmo");
        venmo.ShouldNotBeNull();
        venmo.DisplayName.ShouldBe("Venmo");
        venmo.IsExpressCheckout.ShouldBeTrue();

        // Verify supported Local Payment Methods exist and unsupported SEPA is removed
        methods.ShouldContain(m => m.Alias == "ideal");
        methods.ShouldContain(m => m.Alias == "bancontact");
        methods.ShouldNotContain(m => m.Alias == "sepa");
        methods.ShouldContain(m => m.Alias == "eps");
        methods.ShouldContain(m => m.Alias == "p24");
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsExpectedFields()
    {
        // Act
        var fields = (await _provider.GetConfigurationFieldsAsync()).ToList();

        // Assert
        fields.Count.ShouldBe(8);

        // Verify required configuration fields
        var merchantId = fields.FirstOrDefault(f => f.Key == "merchantId");
        merchantId.ShouldNotBeNull();
        merchantId!.IsRequired.ShouldBeTrue();

        var publicKey = fields.FirstOrDefault(f => f.Key == "publicKey");
        publicKey.ShouldNotBeNull();
        publicKey!.IsRequired.ShouldBeTrue();

        var privateKey = fields.FirstOrDefault(f => f.Key == "privateKey");
        privateKey.ShouldNotBeNull();
        privateKey!.IsRequired.ShouldBeTrue();
        privateKey.IsSensitive.ShouldBeTrue();

        var merchantAccountId = fields.FirstOrDefault(f => f.Key == "merchantAccountId");
        merchantAccountId.ShouldNotBeNull();
        merchantAccountId!.IsRequired.ShouldBeFalse();

        var merchantAccountIdsByCurrency = fields.FirstOrDefault(f => f.Key == "merchantAccountIdsByCurrency");
        merchantAccountIdsByCurrency.ShouldNotBeNull();
        merchantAccountIdsByCurrency!.IsRequired.ShouldBeFalse();

        var googleMerchantId = fields.FirstOrDefault(f => f.Key == "googleMerchantId");
        googleMerchantId.ShouldNotBeNull();
        googleMerchantId!.IsRequired.ShouldBeFalse();

        var captureMode = fields.FirstOrDefault(f => f.Key == "captureMode");
        captureMode.ShouldNotBeNull();
        captureMode!.IsRequired.ShouldBeFalse();
        captureMode.DefaultValue.ShouldBe("automatic");

        var requireThreeDSecure = fields.FirstOrDefault(f => f.Key == "requireThreeDSecure");
        requireThreeDSecure.ShouldNotBeNull();
        requireThreeDSecure!.IsRequired.ShouldBeFalse();
        requireThreeDSecure.DefaultValue.ShouldBe("false");
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenNotConfigured_ReturnsFailure()
    {
        // Arrange
        var request = new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 100m,
            Currency = "USD",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        };

        // Act
        var result = await _provider.CreatePaymentSessionAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
        result.ErrorMessage.ShouldContain("configured");
    }

    [Fact]
    public async Task ProcessPaymentAsync_WhenNotConfigured_ReturnsFailure()
    {
        // Arrange
        var request = new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "braintree",
            Amount = 100m,
            PaymentMethodToken = "test_nonce"
        };

        // Act
        var result = await _provider.ProcessPaymentAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task RefundPaymentAsync_WhenNotConfigured_ReturnsFailure()
    {
        // Arrange
        var request = new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "test_transaction_id",
            Amount = 50m,
            Reason = "Customer requested"
        };

        // Act
        var result = await _provider.RefundPaymentAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task ValidateWebhookAsync_WithMissingSignature_ReturnsFalse()
    {
        // Arrange
        var payload = "test_payload";
        var headers = new Dictionary<string, string>();

        // Act
        var result = await _provider.ValidateWebhookAsync(payload, headers);

        // Assert
        result.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessWebhookAsync_WhenNotConfigured_ReturnsFailure()
    {
        // Arrange
        var payload = "test_payload";
        var headers = new Dictionary<string, string>();

        // Act
        var result = await _provider.ProcessWebhookAsync(payload, headers);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
        result.ErrorMessage!.ShouldContain("configured");
    }

    [Fact]
    public async Task ProcessExpressCheckoutAsync_WhenNotConfigured_ReturnsFailure()
    {
        // Arrange
        var request = new ExpressCheckoutRequest
        {
            BasketId = Guid.NewGuid(),
            MethodAlias = "applepay",
            PaymentToken = "test_token",
            Amount = 100m,
            Currency = "USD",
            CustomerData = new ExpressCheckoutCustomerData
            {
                Email = "test@example.com",
                FullName = "Test User",
                ShippingAddress = new ExpressCheckoutAddress
                {
                    AddressOne = "123 Test St",
                    TownCity = "Test City",
                    CountyState = "TS",
                    PostalCode = "12345",
                    CountryCode = "US"
                }
            }
        };

        // Act
        var result = await _provider.ProcessExpressCheckoutAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
    }

    [Fact]
    public void Metadata_HasCorrectValues()
    {
        // Assert
        _provider.Metadata.Alias.ShouldBe("braintree");
        _provider.Metadata.DisplayName.ShouldBe("Braintree");
        _provider.Metadata.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Braintree);
        _provider.Metadata.SupportsRefunds.ShouldBeTrue();
        _provider.Metadata.SupportsPartialRefunds.ShouldBeTrue();
    }

    [Fact]
    public void GetAvailablePaymentMethods_UsesCatalogIcons()
    {
        var methods = _provider.GetAvailablePaymentMethods().ToList();

        methods.First(m => m.Alias == "paypal").IconHtml.ShouldBe(ProviderBrandLogoCatalog.PayPal);
        methods.First(m => m.Alias == "applepay").IconHtml.ShouldBe(ProviderBrandLogoCatalog.ApplePay);
        methods.First(m => m.Alias == "googlepay").IconHtml.ShouldBe(ProviderBrandLogoCatalog.GooglePay);
        methods.First(m => m.Alias == "venmo").IconHtml.ShouldBe(ProviderBrandLogoCatalog.Venmo);
        methods.First(m => m.Alias == "ideal").IconHtml.ShouldBe(ProviderBrandLogoCatalog.Ideal);
        methods.First(m => m.Alias == "bancontact").IconHtml.ShouldBe(ProviderBrandLogoCatalog.Bancontact);
        methods.First(m => m.Alias == "eps").IconHtml.ShouldBe(ProviderBrandLogoCatalog.Eps);
        methods.First(m => m.Alias == "p24").IconHtml.ShouldBe(ProviderBrandLogoCatalog.P24);
    }

    [Fact]
    public void GetAvailablePaymentMethods_CardsMethod_UsesHostedFieldsIntegrationType()
    {
        // Act
        var methods = _provider.GetAvailablePaymentMethods().ToList();
        var cardsMethod = methods.FirstOrDefault(m => m.Alias == "cards");

        // Assert - Verify cards uses HostedFields (not Drop-in)
        cardsMethod.ShouldNotBeNull();
        cardsMethod!.IntegrationType.ShouldBe(PaymentIntegrationType.HostedFields);
        cardsMethod.IsExpressCheckout.ShouldBeFalse();
        cardsMethod.MethodType.ShouldBe(PaymentMethodTypes.Cards);
    }

    [Fact]
    public void GetAvailablePaymentMethods_ExpressMethods_UseWidgetIntegrationType()
    {
        // Act
        var methods = _provider.GetAvailablePaymentMethods().ToList();

        // Assert - PayPal uses Widget and is express checkout
        var paypal = methods.FirstOrDefault(m => m.Alias == "paypal");
        paypal.ShouldNotBeNull();
        paypal!.IntegrationType.ShouldBe(PaymentIntegrationType.Widget);
        paypal.IsExpressCheckout.ShouldBeTrue();
        paypal.MethodType.ShouldBe(PaymentMethodTypes.PayPal);

        // Assert - Apple Pay uses Widget and is express checkout
        var applePay = methods.FirstOrDefault(m => m.Alias == "applepay");
        applePay.ShouldNotBeNull();
        applePay!.IntegrationType.ShouldBe(PaymentIntegrationType.Widget);
        applePay.IsExpressCheckout.ShouldBeTrue();
        applePay.MethodType.ShouldBe(PaymentMethodTypes.ApplePay);

        // Assert - Google Pay uses Widget and is express checkout
        var googlePay = methods.FirstOrDefault(m => m.Alias == "googlepay");
        googlePay.ShouldNotBeNull();
        googlePay!.IntegrationType.ShouldBe(PaymentIntegrationType.Widget);
        googlePay.IsExpressCheckout.ShouldBeTrue();
        googlePay.MethodType.ShouldBe(PaymentMethodTypes.GooglePay);
    }

    [Theory]
    [InlineData("paypal")]
    [InlineData("applepay")]
    [InlineData("googlepay")]
    public async Task GetExpressCheckoutClientConfigAsync_WhenNotConfigured_ReturnsNull(string methodAlias)
    {
        // Act - Without credentials, should return null
        var result = await _provider.GetExpressCheckoutClientConfigAsync(
            methodAlias,
            amount: 100m,
            currency: "USD");

        // Assert
        result.ShouldBeNull();
    }

    [Theory]
    [InlineData("cards")] // Not an express method
    [InlineData("unknown")]
    [InlineData("")]
    public async Task GetExpressCheckoutClientConfigAsync_ForNonExpressMethods_ReturnsNull(string methodAlias)
    {
        // Act
        var result = await _provider.GetExpressCheckoutClientConfigAsync(
            methodAlias,
            amount: 100m,
            currency: "USD");

        // Assert
        result.ShouldBeNull();
    }

    [Fact]
    public async Task GetWebhookEventTemplatesAsync_ReturnsExpectedEvents()
    {
        // Act
        var templates = await _provider.GetWebhookEventTemplatesAsync();

        // Assert
        templates.ShouldNotBeNull();
        templates.Count.ShouldBe(20);

        // Verify transaction events
        templates.ShouldContain(t => t.EventType == "transaction_settled" &&
                                     t.MerchelloEventType == WebhookEventType.PaymentCompleted);
        templates.ShouldContain(t => t.EventType == "transaction_settlement_declined" &&
                                     t.MerchelloEventType == WebhookEventType.PaymentFailed);

        // Verify dispute events
        templates.ShouldContain(t => t.EventType == "dispute_opened" &&
                                     t.MerchelloEventType == WebhookEventType.DisputeOpened);
        templates.ShouldContain(t => t.EventType == "dispute_won" &&
                                     t.MerchelloEventType == WebhookEventType.DisputeResolved);
        templates.ShouldContain(t => t.EventType == "dispute_lost" &&
                                     t.MerchelloEventType == WebhookEventType.DisputeResolved);
        templates.ShouldContain(t => t.EventType == "dispute_accepted" &&
                                     t.MerchelloEventType == WebhookEventType.DisputeResolved);

        // Verify local payment events
        templates.ShouldContain(t => t.EventType == "local_payment_funded" &&
                                     t.MerchelloEventType == WebhookEventType.PaymentCompleted);
        templates.ShouldContain(t => t.EventType == "local_payment_completed" &&
                                     t.MerchelloEventType == WebhookEventType.PaymentCompleted);
        templates.ShouldContain(t => t.EventType == "local_payment_reversed" &&
                                     t.MerchelloEventType == WebhookEventType.RefundCompleted);
        templates.ShouldContain(t => t.EventType == "local_payment_expired" &&
                                     t.MerchelloEventType == WebhookEventType.PaymentFailed);

        // Verify subscription & refund events
        templates.ShouldContain(t => t.EventType == "subscription_billing_skipped" &&
                                     t.MerchelloEventType == WebhookEventType.SubscriptionRenewed);
        templates.ShouldContain(t => t.EventType == "refund_failed" &&
                                     t.MerchelloEventType == WebhookEventType.RefundFailed);
        templates.ShouldContain(t => t.EventType == "subscription_charged_successfully" &&
                                     t.MerchelloEventType == WebhookEventType.SubscriptionRenewed);
        templates.ShouldContain(t => t.EventType == "subscription_went_past_due" &&
                                     t.MerchelloEventType == WebhookEventType.SubscriptionPaymentFailed);
        templates.ShouldContain(t => t.EventType == "subscription_went_active" &&
                                     t.MerchelloEventType == WebhookEventType.SubscriptionResumed);
        templates.ShouldContain(t => t.EventType == "subscription_canceled" &&
                                     t.MerchelloEventType == WebhookEventType.SubscriptionCancelled);
        templates.ShouldContain(t => t.EventType == "subscription_expired" &&
                                     t.MerchelloEventType == WebhookEventType.SubscriptionEnded);

        // Verify additional events
        templates.ShouldContain(t => t.EventType == "dispute_under_review");
        templates.ShouldContain(t => t.EventType == "transaction_disbursed");
    }

    [Theory]
    [InlineData("transaction_settled")]
    [InlineData("transaction_settlement_declined")]
    [InlineData("dispute_opened")]
    [InlineData("local_payment_funded")]
    public async Task GenerateTestWebhookPayloadAsync_GeneratesValidPayload(string eventType)
    {
        // Arrange
        var parameters = new TestWebhookParameters
        {
            EventType = eventType,
            TransactionId = "test_txn_123",
            InvoiceId = Guid.NewGuid(),
            Amount = 99.99m
        };

        // Act
        var (payload, headers) = await _provider.GenerateTestWebhookPayloadAsync(parameters);

        // Assert
        payload.ShouldNotBeNullOrEmpty();
        headers.ShouldContainKey("bt_signature");
        headers.ShouldContainKey("Content-Type");
        headers["Content-Type"].ShouldBe("application/x-www-form-urlencoded");

        // Payload should be base64 encoded XML
        var decodedPayload = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        decodedPayload.ShouldContain("<?xml");
        decodedPayload.ShouldContain($"<kind>{eventType}</kind>");
    }

    [Fact]
    public async Task ProcessWebhookAsync_WithSkipValidation_MapsLocalPaymentFundedToPaymentCompleted()
    {
        // Arrange
        var parameters = new TestWebhookParameters
        {
            EventType = "local_payment_funded",
            TransactionId = "test_txn_funded_123",
            InvoiceId = Guid.NewGuid(),
            Amount = 54.32m
        };

        var (payload, headers) = await _provider.GenerateTestWebhookPayloadAsync(parameters);
        headers["X-Merchello-Skip-Validation"] = "true";

        // Act
        var result = await _provider.ProcessWebhookAsync(payload, headers);

        // Assert
        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.TransactionId.ShouldBe("test_txn_funded_123");
        result.Amount.ShouldBe(54.32m);
    }

    [Fact]
    public void BraintreeWebSdkVersion_IsUpgradedTo3_148_0()
    {
        BraintreePaymentProvider.BraintreeWebSdkVersion.ShouldBe("3.148.0");
    }

    [Fact]
    public async Task ConfigureAsync_WithNullConfiguration_ClearsPreviousGateway()
    {
        // Arrange: configure valid credentials first, then clear configuration
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "merchant_123",
            ["publicKey"] = "pub_123",
            ["privateKey"] = "priv_123"
        }, isTestMode: true));

        // Act: clear configuration
        await _provider.ConfigureAsync(null);

        // Assert: gateway must be cleared so stale credentials cannot be used
        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "braintree",
            Amount = 50m,
            PaymentMethodToken = "nonce_123"
        });
        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("configured");
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_Uses3_148_0_AndRoundedAmount_AndResolvedLocalMerchantAccount()
    {
        var currencyMock = new Mock<ICurrencyService>();
        currencyMock.Setup(c => c.Round(19.999m, "EUR")).Returns(20.00m);
        currencyMock.Setup(c => c.GetDecimalPlaces("EUR")).Returns(2);

        var provider = new BraintreePaymentProvider(Mock.Of<ILogger<BraintreePaymentProvider>>(), currencyMock.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["merchantAccountId"] = "default_acct",
            ["merchantAccountIdsByCurrency"] = "EUR:eur_acct,USD:usd_acct"
        }, isTestMode: true));

        var gatewayMock = new Mock<IBraintreeGateway>();
        var clientTokenMock = new Mock<IClientTokenGateway>();
        clientTokenMock
            .Setup(c => c.GenerateAsync(It.IsAny<ClientTokenRequest>()))
            .ReturnsAsync("ct_token_123");
        gatewayMock.SetupGet(g => g.ClientToken).Returns(clientTokenMock.Object);
        provider.SetGatewayForTesting(gatewayMock.Object);

        // Cards session
        var cardSession = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "cards",
            Amount = 19.999m,
            Currency = "eur",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        cardSession.Success.ShouldBeTrue();
        cardSession.JavaScriptSdkUrl!.ShouldContain("/web/3.148.0/js/client.min.js");
        cardSession.SdkConfiguration!["amount"].ShouldBe(20.00m);
        cardSession.SdkConfiguration["currency"].ShouldBe("EUR");
        cardSession.SdkConfiguration["decimalPlaces"].ShouldBe(2);

        // Local payment session uses resolved EUR merchant account
        var localSession = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "ideal",
            Amount = 19.999m,
            Currency = "eur",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        localSession.Success.ShouldBeTrue();
        localSession.SdkConfiguration!["merchantAccountId"].ShouldBe("eur_acct");
        localSession.SdkConfiguration["amount"].ShouldBe(20.00m);
        localSession.SdkConfiguration["currency"].ShouldBe("EUR");
        localSession.SdkConfiguration["decimalPlaces"].ShouldBe(2);
    }

    [Fact]
    public async Task ProcessPaymentAsync_RejectsZeroOrMissingAmount()
    {
        var gatewayMock = new Mock<IBraintreeGateway>();
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "braintree",
            Amount = 0m,
            PaymentMethodToken = "fake-valid-nonce"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("greater than zero");
    }

    [Fact]
    public async Task ProcessPaymentAsync_OmitsCustomFields_SetsOrderId_ApiRequestKey_ManualCapture_And3DS()
    {
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["captureMode"] = "manual",
            ["requireThreeDSecure"] = "true"
        }, isTestMode: true));

        TransactionRequest? capturedRequest = null;
        var txMock = new Mock<Transaction>();
        txMock.SetupGet(t => t.Id).Returns("bt_tx_123");
        txMock.SetupGet(t => t.Amount).Returns(49.95m);
        txMock.SetupGet(t => t.Status).Returns(TransactionStatus.AUTHORIZED);
        txMock.SetupGet(t => t.CurrencyIsoCode).Returns("USD");

        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock
            .Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>()))
            .Callback<TransactionRequest>(r => capturedRequest = r)
            .ReturnsAsync(new ResultImpl<Transaction>(txMock.Object));

        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Transaction).Returns(txGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var invoiceId = Guid.NewGuid();
        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "braintree",
            MethodAlias = "cards",
            Amount = 49.95m,
            CurrencyCode = "USD",
            PaymentMethodToken = "fake-nonce",
            IdempotencyKey = "idem-bt-001"
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Authorized);
        capturedRequest.ShouldNotBeNull();
        capturedRequest!.CustomFields.ShouldBeEmpty();
        capturedRequest.OrderId.ShouldBe(invoiceId.ToString());
        capturedRequest.ApiRequestKey.ShouldBe("idem-bt-001");
        capturedRequest.Options.SubmitForSettlement.ShouldBe(false);
        capturedRequest.Options.ThreeDSecure.ShouldNotBeNull();
        capturedRequest.Options.ThreeDSecure!.Required.ShouldBe(true);
    }

    /// <summary>The browser names the payment method, so with "Require 3D Secure" the nonce itself must say what it is.</summary>
    [Theory]
    [InlineData("ideal", false, "CreditCard", true)]
    [InlineData("paypal", false, "PayPalAccount", false)]
    [InlineData("googlepay", true, "CreditCard", true)]
    [InlineData("googlepay", true, "AndroidPayCard", false)]
    [InlineData("paypal", true, "PayPalAccount", false)]
    public async Task Sale_WhenThreeDSecureIsRequired_CardUnderAnotherMethodName_StillNeedsIt(
        string methodAlias, bool isExpress, string nonceType, bool isThreeDSecureExpected)
    {
        var nonce = new Mock<PaymentMethodNonce>();
        nonce.SetupGet(x => x.Type).Returns(nonceType);
        var sales = await SetUpThreeDSecureSaleAsync(isRequired: true, nonces => nonces.Setup(x => x.FindAsync("nonce")).ReturnsAsync(nonce.Object));

        (await PayAsync(methodAlias, isExpress)).Success.ShouldBeTrue();

        (sales.ShouldHaveSingleItem().Options.ThreeDSecure?.Required ?? false).ShouldBe(isThreeDSecureExpected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sale_WhenThreeDSecureIsRequired_AndTheNonceCannotBeChecked_ChargesNothing(bool isExpress)
    {
        var sales = await SetUpThreeDSecureSaleAsync(isRequired: true, nonces => nonces.Setup(x => x.FindAsync("nonce")).ThrowsAsync(new TimeoutException()));

        var (success, isTransient) = await PayAsync("paypal", isExpress);

        success.ShouldBeFalse();
        isTransient.ShouldBeFalse("nothing was sent, so nothing can have been charged");
        sales.ShouldBeEmpty();
    }

    /// <summary>
    /// A nonce works once, so Braintree may no longer know it when a lost answer is asked for again. The sale has the key of the
    /// first one, and only its answer tells whether the shopper paid.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sale_WhenThreeDSecureIsRequired_AndTheNonceIsUsedUp_AsksForTheFirstAnswer(bool isExpress)
    {
        var sales = await SetUpThreeDSecureSaleAsync(isRequired: true, nonces => nonces.Setup(x => x.FindAsync("nonce")).ThrowsAsync(new NotFoundException()));

        (await PayAsync("paypal", isExpress)).Success.ShouldBeTrue();

        sales.ShouldHaveSingleItem().Options.ThreeDSecure.ShouldBeNull();
    }

    [Fact]
    public async Task Sale_WhenThreeDSecureIsNotRequired_DoesNotLookUpTheNonce()
    {
        var sales = await SetUpThreeDSecureSaleAsync(isRequired: false, nonces => nonces.Setup(x => x.FindAsync(It.IsAny<string>())).ThrowsAsync(new TimeoutException()));

        (await PayAsync("paypal", isExpress: false)).Success.ShouldBeTrue();
        (await PayAsync("googlepay", isExpress: true)).Success.ShouldBeTrue();

        sales.ShouldAllBe(x => x.Options.ThreeDSecure == null);
    }

    private async Task<List<TransactionRequest>> SetUpThreeDSecureSaleAsync(bool isRequired, Action<Mock<IPaymentMethodNonceGateway>> setUpNonces)
    {
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["requireThreeDSecure"] = isRequired ? "true" : "false"
        }, isTestMode: true));

        var sale = new Mock<Transaction>();
        sale.SetupGet(t => t.Id).Returns("bt_tx");
        sale.SetupGet(t => t.Amount).Returns(20m);
        sale.SetupGet(t => t.Status).Returns(TransactionStatus.SUBMITTED_FOR_SETTLEMENT);
        List<TransactionRequest> sales = [];
        var transactions = new Mock<ITransactionGateway>();
        transactions.Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>()))
            .Callback<TransactionRequest>(sales.Add)
            .ReturnsAsync(new ResultImpl<Transaction>(sale.Object));
        var nonces = new Mock<IPaymentMethodNonceGateway>();
        setUpNonces(nonces);
        var gateway = new Mock<IBraintreeGateway>();
        gateway.SetupGet(g => g.Transaction).Returns(transactions.Object);
        gateway.SetupGet(g => g.PaymentMethodNonce).Returns(nonces.Object);
        _provider.SetGatewayForTesting(gateway.Object);
        return sales;
    }

    private async Task<(bool Success, bool IsTransient)> PayAsync(string methodAlias, bool isExpress)
    {
        if (isExpress)
        {
            var express = CreateExpressRequest();
            express.MethodAlias = methodAlias;
            var expressResult = await _provider.ProcessExpressCheckoutAsync(express);
            return (expressResult.Success, expressResult.IsTransientFailure);
        }

        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "braintree",
            MethodAlias = methodAlias,
            Amount = 20m,
            CurrencyCode = "USD",
            PaymentMethodToken = "nonce"
        });
        return (result.Success, result.IsTransientFailure);
    }

    [Fact]
    public async Task GetExpressCheckoutClientConfigAsync_GoogleMerchantIdAndDisplayNameAndVenmoUsage()
    {
        var clientTokenMock = new Mock<IClientTokenGateway>();
        clientTokenMock.Setup(c => c.GenerateAsync(It.IsAny<ClientTokenRequest>())).ReturnsAsync("ct_express");
        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.ClientToken).Returns(clientTokenMock.Object);

        // Test mode: googleMerchantId must be omitted even if configured, displayName must NOT leak merchantAccountId
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "internal_bt_merchant_id",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["merchantAccountId"] = "internal_acct_usd",
            ["googleMerchantId"] = "BCR2DN4T123456"
        }, isTestMode: true));
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var sandboxConfig = await _provider.GetExpressCheckoutClientConfigAsync("googlepay", 25m, "USD");
        sandboxConfig.ShouldNotBeNull();
        sandboxConfig!.SdkConfig!.ShouldNotContainKey("googleMerchantId");
        sandboxConfig.SdkConfig["displayName"].ShouldBe("Store");
        sandboxConfig.SdkConfig["paymentMethodUsage"].ShouldBe("single_use");

        // Production mode: googleMerchantId must be the configured Google Merchant ID (never Braintree merchantId)
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "internal_bt_merchant_id",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["merchantAccountId"] = "internal_acct_usd",
            ["googleMerchantId"] = "BCR2DN4T123456"
        }, isTestMode: false));
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var prodConfig = await _provider.GetExpressCheckoutClientConfigAsync("googlepay", 25m, "USD");
        prodConfig.ShouldNotBeNull();
        prodConfig!.SdkConfig!["googleMerchantId"].ShouldBe("BCR2DN4T123456");
    }

    [Fact]
    public async Task RefundPaymentAsync_PassesApiRequestKeyAndRoundedAmount()
    {
        var currencyMock = new Mock<ICurrencyService>();
        currencyMock.Setup(c => c.Round(10.556m, "GBP")).Returns(10.56m);

        var provider = new BraintreePaymentProvider(Mock.Of<ILogger<BraintreePaymentProvider>>(), currencyMock.Object);
        var settledTx = new Mock<Transaction>();
        settledTx.SetupGet(t => t.Id).Returns("tx_orig");
        settledTx.SetupGet(t => t.Status).Returns(TransactionStatus.SETTLED);
        settledTx.SetupGet(t => t.Amount).Returns(50.00m);
        settledTx.SetupGet(t => t.CurrencyIsoCode).Returns("GBP");

        var refundTx = new Mock<Transaction>();
        refundTx.SetupGet(t => t.Id).Returns("tx_ref_1");
        refundTx.SetupGet(t => t.Amount).Returns(10.56m);

        TransactionRefundRequest? capturedRefundReq = null;
        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock.Setup(t => t.FindAsync("tx_orig")).ReturnsAsync(settledTx.Object);
        txGatewayMock
            .Setup(t => t.RefundAsync("tx_orig", It.IsAny<TransactionRefundRequest>()))
            .Callback<string, TransactionRefundRequest>((_, req) => capturedRefundReq = req)
            .ReturnsAsync(new ResultImpl<Transaction>(refundTx.Object));

        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Transaction).Returns(txGatewayMock.Object);
        provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tx_orig",
            Amount = 10.556m,
            CurrencyCode = "GBP",
            IdempotencyKey = "ref-idem-99"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("tx_ref_1");
        capturedRefundReq.ShouldNotBeNull();
        capturedRefundReq!.Amount.ShouldBe(10.56m);
        capturedRefundReq.ApiRequestKey.ShouldBe("ref-idem-99");
    }

    [Theory]
    [InlineData("dispute_accepted", "lost")]
    [InlineData("dispute_auto_accepted", "lost")]
    [InlineData("dispute_expired", "lost")]
    [InlineData("dispute_won", "won")]
    public async Task ProcessWebhookAsync_DisputeResolutions_ExtractOutcomeOriginalTxAndCurrency(
        string eventType,
        string expectedOutcome)
    {
        var (payload, headers) = await _provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = eventType,
            TransactionId = "tx_disputed_42",
            Amount = 75.50m,
            Currency = "GBP"
        });
        headers["X-Merchello-Skip-Validation"] = "true";

        var result = await _provider.ProcessWebhookAsync(payload, headers);

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        result.DisputeOutcome.ShouldBe(expectedOutcome);
        result.OriginalTransactionId.ShouldBe("tx_disputed_42");
        result.CurrencyCode.ShouldBe("GBP");
        result.Amount.ShouldBe(75.50m);
    }

    [Fact]
    public async Task ProcessWebhookAsync_SubscriptionWentPastDueAndActiveAndRefundFailed()
    {
        var (pastDuePayload, pastDueHeaders) = await _provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "subscription_went_past_due",
            TransactionId = "tx_sub_1",
            Amount = 29.00m,
            Currency = "USD"
        });
        pastDueHeaders["X-Merchello-Skip-Validation"] = "true";
        var pastDueResult = await _provider.ProcessWebhookAsync(pastDuePayload, pastDueHeaders);
        pastDueResult.Success.ShouldBeTrue();
        pastDueResult.EventType.ShouldBe(WebhookEventType.SubscriptionPaymentFailed);
        pastDueResult.CurrencyCode.ShouldBe("USD");

        var (activePayload, activeHeaders) = await _provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "subscription_went_active",
            TransactionId = "tx_sub_2",
            Amount = 29.00m,
            Currency = "USD"
        });
        activeHeaders["X-Merchello-Skip-Validation"] = "true";
        var activeResult = await _provider.ProcessWebhookAsync(activePayload, activeHeaders);
        activeResult.Success.ShouldBeTrue();
        activeResult.EventType.ShouldBe(WebhookEventType.SubscriptionResumed);

        var (refundFailPayload, refundFailHeaders) = await _provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "refund_failed",
            TransactionId = "tx_ref_fail",
            Amount = 15.00m,
            Currency = "USD"
        });
        refundFailHeaders["X-Merchello-Skip-Validation"] = "true";
        var refundFailResult = await _provider.ProcessWebhookAsync(refundFailPayload, refundFailHeaders);
        refundFailResult.Success.ShouldBeTrue();
        refundFailResult.EventType.ShouldBe(WebhookEventType.RefundFailed);
        refundFailResult.TransactionId.ShouldBe("tx_ref_fail");
    }

    [Fact]
    public async Task UpdateSubscriptionQuantityAsync_WithoutUnitAmount_FailsExplicitly()
    {
        var gatewayMock = new Mock<IBraintreeGateway>();
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await _provider.UpdateSubscriptionQuantityAsync("sub_123", quantity: 3);

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("unitAmount");
    }

    [Fact]
    public async Task GetProviderSubscriptionAsync_MapsPendingToTrialing()
    {
        var subMock = new Mock<Subscription>();
        subMock.SetupGet(s => s.Id).Returns("sub_pending_1");
        subMock.SetupGet(s => s.PlanId).Returns("plan_monthly");
        subMock.SetupGet(s => s.Status).Returns(global::Braintree.SubscriptionStatus.PENDING);
        subMock.SetupGet(s => s.HasTrialPeriod).Returns(true);
        subMock.SetupGet(s => s.FirstBillingDate).Returns(DateTime.UtcNow.AddDays(14));

        var subGatewayMock = new Mock<ISubscriptionGateway>();
        subGatewayMock.Setup(s => s.FindAsync("sub_pending_1")).ReturnsAsync(subMock.Object);

        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Subscription).Returns(subGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await _provider.GetProviderSubscriptionAsync("sub_pending_1");

        result.Success.ShouldBeTrue();
        result.ProviderSubscriptionId.ShouldBe("sub_pending_1");
        result.Status.ShouldBe(Merchello.Core.Subscriptions.Models.SubscriptionStatus.Trialing);
        result.ProviderPlanId.ShouldBe("plan_monthly");
    }

    [Fact]
    public async Task HandleLocalPaymentCompleted_KeysNotAllowedForTheAccount_IsSentWithoutKey()
    {
        var invoiceId = Guid.NewGuid();
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <notification>
                <kind>local_payment_completed</kind>
                <timestamp type="datetime">2026-01-01T00:00:00Z</timestamp>
                <subject>
                    <local-payment>
                        <payment-id>PAYID-LP-1</payment-id>
                        <order-id>{invoiceId}</order-id>
                        <amount>42.50</amount>
                        <currency-iso-code>EUR</currency-iso-code>
                        <payment-method-nonce>lp-nonce</payment-method-nonce>
                    </local-payment>
                </subject>
            </notification>
            """;
        var xmlDoc = new XmlDocument();
        xmlDoc.LoadXml(xml);
        var errors = new ValidationErrors();
        errors.AddError("transaction", new ValidationError("api_request_key", "915231", "Not allowed"));
        var sale = new Mock<Transaction>();
        sale.SetupGet(t => t.Id).Returns("bt_lp");
        sale.SetupGet(t => t.Amount).Returns(42.50m);
        List<string?> keys = [];
        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock
            .Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>()))
            .ReturnsAsync((TransactionRequest request) =>
            {
                keys.Add(request.ApiRequestKey);
                return request.ApiRequestKey == null ? new ResultImpl<Transaction>(sale.Object) : new ResultImpl<Transaction>(errors);
            });
        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Transaction).Returns(txGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await _provider.ProcessBraintreeNotificationAsync(
            new WebhookNotification(new NodeWrapper(xmlDoc.DocumentElement!), gatewayMock.Object),
            Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)));

        result.TransactionId.ShouldBe("bt_lp", result.ErrorMessage);
        keys.ShouldBe(["PAYID-LP-1", null]);
    }

    [Fact]
    public async Task HandleLocalPaymentCompleted_WithoutTransaction_ExecutesSaleWithPaymentIdApiRequestKey()
    {
        var invoiceId = Guid.NewGuid();
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <notification>
                <kind>local_payment_completed</kind>
                <timestamp type="datetime">2026-01-01T00:00:00Z</timestamp>
                <subject>
                    <local-payment>
                        <payment-id>PAYID-LP-999</payment-id>
                        <order-id>{invoiceId}</order-id>
                        <amount>42.50</amount>
                        <currency-iso-code>EUR</currency-iso-code>
                        <payment-method-nonce>lp-nonce-abc</payment-method-nonce>
                    </local-payment>
                </subject>
            </notification>
            """;
        var rawPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));

        var xmlDoc = new XmlDocument();
        xmlDoc.LoadXml(xml);
        var gatewayMock = new Mock<IBraintreeGateway>();
        var notification = new WebhookNotification(new NodeWrapper(xmlDoc.DocumentElement!), gatewayMock.Object);

        TransactionRequest? capturedSaleReq = null;
        var createdTx = new Mock<Transaction>();
        createdTx.SetupGet(t => t.Id).Returns("bt_lp_settled_1");
        createdTx.SetupGet(t => t.OrderId).Returns(invoiceId.ToString());
        createdTx.SetupGet(t => t.Amount).Returns(42.50m);
        createdTx.SetupGet(t => t.CurrencyIsoCode).Returns("EUR");

        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock
            .Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>()))
            .Callback<TransactionRequest>(r => capturedSaleReq = r)
            .ReturnsAsync(new ResultImpl<Transaction>(createdTx.Object));

        gatewayMock.SetupGet(g => g.Transaction).Returns(txGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await _provider.ProcessBraintreeNotificationAsync(notification, rawPayload);

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.TransactionId.ShouldBe("bt_lp_settled_1");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(42.50m);
        result.CurrencyCode.ShouldBe("EUR");
        capturedSaleReq.ShouldNotBeNull();
        capturedSaleReq!.ApiRequestKey.ShouldBe("PAYID-LP-999");
        capturedSaleReq.PaymentMethodNonce.ShouldBe("lp-nonce-abc");
        capturedSaleReq.OrderId.ShouldBe(invoiceId.ToString());
    }

    [Fact]
    public async Task HandleLocalPaymentCompleted_FailsClosed_WhenAmountMissingOrCurrencyAccountUnmapped()
    {
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["merchantAccountIdsByCurrency"] = "USD:usd_acct"
        }, isTestMode: true));

        var txGatewayMock = new Mock<ITransactionGateway>();
        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Transaction).Returns(txGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        // 1. Missing/zero amount must fail closed without calling SaleAsync
        var zeroAmountXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <notification>
                <kind>local_payment_completed</kind>
                <timestamp type="datetime">2026-01-01T00:00:00Z</timestamp>
                <subject>
                    <local-payment>
                        <payment-id>PAYID-LP-ZERO</payment-id>
                        <order-id>{Guid.NewGuid()}</order-id>
                        <currency-iso-code>USD</currency-iso-code>
                        <payment-method-nonce>lp-nonce-zero</payment-method-nonce>
                    </local-payment>
                </subject>
            </notification>
            """;
        var zeroDoc = new XmlDocument();
        zeroDoc.LoadXml(zeroAmountXml);
        var zeroNotification = new WebhookNotification(new NodeWrapper(zeroDoc.DocumentElement!), gatewayMock.Object);

        var zeroResult = await _provider.ProcessBraintreeNotificationAsync(
            zeroNotification,
            Convert.ToBase64String(Encoding.UTF8.GetBytes(zeroAmountXml)));
        zeroResult.Success.ShouldBeFalse();
        txGatewayMock.Verify(t => t.SaleAsync(It.IsAny<TransactionRequest>()), Times.Never);

        // 2. Unmapped currency with multi-currency mapping configured must fail closed
        var unmappedCurrencyXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <notification>
                <kind>local_payment_completed</kind>
                <timestamp type="datetime">2026-01-01T00:00:00Z</timestamp>
                <subject>
                    <local-payment>
                        <payment-id>PAYID-LP-EUR</payment-id>
                        <order-id>{Guid.NewGuid()}</order-id>
                        <amount>35.00</amount>
                        <currency-iso-code>EUR</currency-iso-code>
                        <payment-method-nonce>lp-nonce-eur</payment-method-nonce>
                    </local-payment>
                </subject>
            </notification>
            """;
        var unmappedDoc = new XmlDocument();
        unmappedDoc.LoadXml(unmappedCurrencyXml);
        var unmappedNotification = new WebhookNotification(new NodeWrapper(unmappedDoc.DocumentElement!), gatewayMock.Object);

        var unmappedResult = await _provider.ProcessBraintreeNotificationAsync(
            unmappedNotification,
            Convert.ToBase64String(Encoding.UTF8.GetBytes(unmappedCurrencyXml)));
        unmappedResult.Success.ShouldBeFalse();
        txGatewayMock.Verify(t => t.SaleAsync(It.IsAny<TransactionRequest>()), Times.Never);
    }

    [Theory]
    [InlineData("manual", "authorize")]
    [InlineData("automatic", "capture")]
    public async Task GetExpressCheckoutClientConfigAsync_EmitsPayPalIntentMatchingCaptureMode(
        string captureMode,
        string expectedIntent)
    {
        var clientTokenMock = new Mock<IClientTokenGateway>();
        clientTokenMock.Setup(c => c.GenerateAsync(It.IsAny<ClientTokenRequest>())).ReturnsAsync("ct_pp_intent");
        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.ClientToken).Returns(clientTokenMock.Object);

        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["captureMode"] = captureMode
        }, isTestMode: true));
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var config = await _provider.GetExpressCheckoutClientConfigAsync("paypal", 50m, "USD");
        config.ShouldNotBeNull();
        config!.SdkConfig!["intent"].ShouldBe(expectedIntent);
    }

    [Theory]
    [InlineData("timeout", true)]
    [InlineData("connection_lost", true)]
    [InlineData("408", true)]
    [InlineData("500", true)]
    [InlineData("502", true)]
    [InlineData("503", true)]
    [InlineData("504", true)]
    [InlineData("unparseable", true)]
    [InlineData("connection_refused", false)]
    [InlineData("400", false)]
    [InlineData("401", false)]
    [InlineData("403", false)]
    [InlineData("404", false)]
    [InlineData("429", false)]
    public async Task Sale_Exceptions_AreTransientOnlyWhenTheShopperMayHaveBeenCharged(string failure, bool expectedTransient)
    {
        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock.Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>())).ThrowsAsync(CreateSaleException(failure));
        SetTransactionGateway(txGatewayMock);

        var payment = await _provider.ProcessPaymentAsync(CreateProcessRequest());
        payment.Success.ShouldBeFalse();
        payment.Status.ShouldBe(PaymentResultStatus.Failed);
        payment.IsTransientFailure.ShouldBe(expectedTransient);

        var express = await _provider.ProcessExpressCheckoutAsync(CreateExpressRequest());
        express.Success.ShouldBeFalse();
        express.IsTransientFailure.ShouldBe(expectedTransient);

        var vaulted = await _provider.ChargeVaultedMethodAsync(CreateVaultedRequest());
        vaulted.Success.ShouldBeFalse();
        vaulted.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Theory]
    [InlineData("915232", true)] // Key already used by an attempt with another nonce
    [InlineData("915233", true)] // Earlier attempt with this key still in flight
    [InlineData("915235", true)] // Braintree could not look the key up
    [InlineData("91508", false)] // Any other validation error: nothing was charged
    public async Task Sale_ValidationErrors_AreTransientOnlyForAnUnresolvedApiRequestKey(string errorCode, bool expectedTransient)
    {
        var errors = new ValidationErrors();
        errors.AddError("transaction", new ValidationError("api_request_key", errorCode, "Rejected"));
        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock
            .Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>()))
            .ReturnsAsync(new ResultImpl<Transaction>(errors));
        SetTransactionGateway(txGatewayMock);

        (await _provider.ProcessPaymentAsync(CreateProcessRequest())).IsTransientFailure.ShouldBe(expectedTransient);
        (await _provider.ProcessExpressCheckoutAsync(CreateExpressRequest())).IsTransientFailure.ShouldBe(expectedTransient);
        (await _provider.ChargeVaultedMethodAsync(CreateVaultedRequest())).IsTransientFailure.ShouldBe(expectedTransient);
    }

    /// <summary>
    /// What Braintree answers when the bank says no: the sale failed, and the declined transaction says why.
    /// </summary>
    [Fact]
    public async Task DeclinedSale_IsDefinitive_AndGivesTheReason()
    {
        var declined = new Mock<Transaction>();
        declined.SetupGet(t => t.Id).Returns("bt_declined");
        declined.SetupGet(t => t.Status).Returns(TransactionStatus.PROCESSOR_DECLINED);
        var answer = new Mock<Result<Transaction>>();
        answer.Setup(r => r.IsSuccess()).Returns(false);
        answer.SetupGet(r => r.Message).Returns("Insufficient Funds");
        answer.SetupGet(r => r.Transaction).Returns(declined.Object);
        var transactions = new Mock<ITransactionGateway>();
        transactions.Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>())).ReturnsAsync(answer.Object);
        SetTransactionGateway(transactions);

        var result = await _provider.ProcessPaymentAsync(CreateProcessRequest());
        result.ErrorMessage.ShouldBe("Payment declined: Insufficient Funds");
        result.IsDefinitive.ShouldBeTrue();

        var expressResult = await _provider.ProcessExpressCheckoutAsync(CreateExpressRequest());
        expressResult.Success.ShouldBeFalse();
        expressResult.IsDefinitive.ShouldBeTrue();
        expressResult.IsTransientFailure.ShouldBeFalse();
    }

    /// <summary>
    /// An account that may not use keys refuses the sale because of the key. A nonce works once, so it can be sent without.
    /// </summary>
    [Fact]
    public async Task Sale_KeysNotAllowedForTheAccount_IsSentWithoutKey_ButNeverForASavedCard()
    {
        var errors = new ValidationErrors();
        errors.AddError("transaction", new ValidationError("api_request_key", "915231", "Not allowed"));
        var sale = new Mock<Transaction>();
        sale.SetupGet(t => t.Id).Returns("bt_tx");
        sale.SetupGet(t => t.Amount).Returns(20m);
        sale.SetupGet(t => t.Status).Returns(TransactionStatus.SUBMITTED_FOR_SETTLEMENT);
        List<string?> keys = [];
        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock
            .Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>()))
            .ReturnsAsync((TransactionRequest request) =>
            {
                keys.Add(request.ApiRequestKey);
                return request.ApiRequestKey == null ? new ResultImpl<Transaction>(sale.Object) : new ResultImpl<Transaction>(errors);
            });
        SetTransactionGateway(txGatewayMock);
        var express = CreateExpressRequest();
        express.ProviderData = new Dictionary<string, string> { ["idempotencyKey"] = "key_1" };

        (await _provider.ProcessExpressCheckoutAsync(express)).TransactionId.ShouldBe("bt_tx");
        keys.ShouldBe(["key_1", null]);
        express.WasSentWithoutKey.ShouldBeTrue();

        (await _provider.ChargeVaultedMethodAsync(CreateVaultedRequest("key_2"))).Success.ShouldBeFalse();
        keys.ShouldBe(["key_1", null, "key_2"]);
    }

    /// <summary>Braintree charged in another currency. Only when that is undone has the shopper paid nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sale_InAnotherCurrency_IsUnclearWhenItCannotBeVoided(bool isVoided)
    {
        var sale = new Mock<Transaction>();
        sale.SetupGet(t => t.Id).Returns("bt_tx_eur");
        sale.SetupGet(t => t.Amount).Returns(20m);
        sale.SetupGet(t => t.Status).Returns(TransactionStatus.SUBMITTED_FOR_SETTLEMENT);
        sale.SetupGet(t => t.CurrencyIsoCode).Returns("EUR");
        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock.Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>())).ReturnsAsync(new ResultImpl<Transaction>(sale.Object));
        if (isVoided)
        {
            txGatewayMock.Setup(t => t.VoidAsync("bt_tx_eur")).ReturnsAsync(new ResultImpl<Transaction>(sale.Object));
        }
        else
        {
            txGatewayMock.Setup(t => t.VoidAsync("bt_tx_eur")).ThrowsAsync(new TaskCanceledException());
        }

        SetTransactionGateway(txGatewayMock);

        var payment = await _provider.ProcessPaymentAsync(CreateProcessRequest());
        payment.ErrorCode.ShouldBe("currency_mismatch");
        payment.IsTransientFailure.ShouldBe(!isVoided);

        var express = await _provider.ProcessExpressCheckoutAsync(CreateExpressRequest());
        express.ErrorCode.ShouldBe("currency_mismatch");
        express.IsTransientFailure.ShouldBe(!isVoided);

        var vaulted = await _provider.ChargeVaultedMethodAsync(CreateVaultedRequest());
        vaulted.ErrorCode.ShouldBe("currency_mismatch");
        vaulted.IsTransientFailure.ShouldBe(!isVoided);
    }

    [Fact]
    public async Task ProcessPaymentAsync_TimeoutBeforeTheSale_IsADefiniteFailure()
    {
        var customerGatewayMock = new Mock<ICustomerGateway>();
        customerGatewayMock.Setup(c => c.FindAsync(It.IsAny<string>())).ThrowsAsync(new TaskCanceledException());
        var txGatewayMock = new Mock<ITransactionGateway>();
        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Customer).Returns(customerGatewayMock.Object);
        gatewayMock.SetupGet(g => g.Transaction).Returns(txGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "braintree",
            Amount = 20m,
            CurrencyCode = "USD",
            PaymentMethodToken = "nonce",
            SavePaymentMethod = true,
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "shopper@example.com"
        });

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
        txGatewayMock.Verify(t => t.SaleAsync(It.IsAny<TransactionRequest>()), Times.Never);
    }

    [Theory]
    [InlineData("ideal", true, PaymentResultStatus.Completed)]
    [InlineData("cards", false, PaymentResultStatus.Authorized)]
    public async Task ProcessPaymentAsync_ManualCapture_StillSettlesLocalPayments(
        string methodAlias,
        bool expectedSubmitForSettlement,
        PaymentResultStatus expectedStatus)
    {
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["captureMode"] = "manual"
        }, isTestMode: true));

        TransactionRequest? captured = null;
        var txMock = new Mock<Transaction>();
        txMock.SetupGet(t => t.Id).Returns("bt_tx_lpm");
        txMock.SetupGet(t => t.Amount).Returns(20m);
        txMock.SetupGet(t => t.CurrencyIsoCode).Returns("EUR");
        txMock.SetupGet(t => t.Status).Returns(expectedSubmitForSettlement ? TransactionStatus.SETTLING : TransactionStatus.AUTHORIZED);
        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock
            .Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>()))
            .Callback<TransactionRequest>(r => captured = r)
            .ReturnsAsync(new ResultImpl<Transaction>(txMock.Object));
        SetTransactionGateway(txGatewayMock);

        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "braintree",
            MethodAlias = methodAlias,
            Amount = 20m,
            CurrencyCode = "EUR",
            PaymentMethodToken = "nonce"
        });

        result.Status.ShouldBe(expectedStatus);
        captured!.Options.SubmitForSettlement.ShouldBe(expectedSubmitForSettlement);
    }

    [Fact]
    public void GetAvailablePaymentMethods_OnlyCardsSupportSubscriptions()
    {
        _provider.GetAvailablePaymentMethods()
            .Where(m => m.SupportsSubscriptions)
            .ShouldHaveSingleItem()
            .Alias.ShouldBe("cards");
    }

    [Theory]
    [InlineData("refund_failed", "credit", WebhookEventType.RefundFailed, "tx_sale")]
    [InlineData("transaction_settlement_declined", "credit", WebhookEventType.RefundFailed, "tx_sale")]
    [InlineData("transaction_settled", "credit", WebhookEventType.RefundCompleted, "tx_sale")]
    [InlineData("transaction_settlement_declined", "sale", WebhookEventType.PaymentFailed, null)]
    [InlineData("transaction_settled", "sale", WebhookEventType.PaymentCompleted, null)]
    public async Task ProcessNotification_TransactionEvents_DistinguishRefundsFromSales(
        string kind,
        string type,
        WebhookEventType expectedEventType,
        string? expectedOriginalTransactionId)
    {
        var refundedId = type == "credit" ? "<refunded-transaction-id>tx_sale</refunded-transaction-id>" : string.Empty;
        var xmlDoc = new XmlDocument();
        xmlDoc.LoadXml($"""
            <notification>
                <kind>{kind}</kind>
                <timestamp type="datetime">2026-01-01T00:00:00Z</timestamp>
                <subject>
                    <transaction>
                        <id>tx_event</id>
                        <type>{type}</type>
                        <amount>15.00</amount>
                        <currency-iso-code>USD</currency-iso-code>
                        {refundedId}
                    </transaction>
                </subject>
            </notification>
            """);
        var notification = new WebhookNotification(new NodeWrapper(xmlDoc.DocumentElement!), Mock.Of<IBraintreeGateway>());

        var result = await _provider.ProcessBraintreeNotificationAsync(notification);

        result.EventType.ShouldBe(expectedEventType);
        result.TransactionId.ShouldBe("tx_event");
        result.OriginalTransactionId.ShouldBe(expectedOriginalTransactionId);
    }

    private void SetTransactionGateway(Mock<ITransactionGateway> txGatewayMock)
    {
        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Transaction).Returns(txGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);
    }

    private static Exception CreateSaleException(string failure) => failure switch
    {
        "timeout" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
        "connection_lost" => new HttpRequestException(HttpRequestError.ResponseEnded),
        "connection_refused" => new HttpRequestException(HttpRequestError.ConnectionError),
        "unparseable" => new XmlException("Root element is missing"),
        "400" => new UnexpectedException { Source = "Unexpected HTTP_RESPONSE BadRequest" },
        "401" => new AuthenticationException(),
        "403" => new AuthorizationException("Forbidden"),
        "404" => new NotFoundException(),
        "408" => new RequestTimeoutException(),
        "429" => new TooManyRequestsException(),
        "500" => new ServerException(),
        "502" => new UnexpectedException { Source = "Unexpected HTTP_RESPONSE BadGateway" },
        "503" => new ServiceUnavailableException(),
        "504" => new GatewayTimeoutException(),
        _ => throw new ArgumentOutOfRangeException(nameof(failure))
    };

    private static ProcessPaymentRequest CreateProcessRequest() => new()
    {
        InvoiceId = Guid.NewGuid(),
        ProviderAlias = "braintree",
        MethodAlias = "cards",
        Amount = 20m,
        CurrencyCode = "USD",
        PaymentMethodToken = "nonce"
    };

    private static ExpressCheckoutRequest CreateExpressRequest() => new()
    {
        BasketId = Guid.NewGuid(),
        MethodAlias = "paypal",
        PaymentToken = "nonce",
        Amount = 20m,
        Currency = "USD",
        CustomerData = new ExpressCheckoutCustomerData { Email = "shopper@example.com", FullName = "Test Shopper" }
    };

    private static ChargeVaultedMethodRequest CreateVaultedRequest(string? idempotencyKey = null) => new()
    {
        InvoiceId = Guid.NewGuid(),
        CustomerId = Guid.NewGuid(),
        ProviderMethodId = "vault_token",
        Amount = 20m,
        CurrencyCode = "USD",
        IdempotencyKey = idempotencyKey
    };
}
