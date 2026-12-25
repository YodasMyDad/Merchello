using System.Net;
using System.Text;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Unit tests for Stripe vaulted payments functionality.
/// </summary>
public class StripeVaultTests
{
    private readonly StripePaymentProvider _provider;

    public StripeVaultTests()
    {
        var currencyServiceMock = new Mock<ICurrencyService>();
        currencyServiceMock.Setup(s => s.GetDecimalPlaces(It.IsAny<string>()))
            .Returns(2);

        var loggerMock = new Mock<ILogger<StripePaymentProvider>>();
        _provider = new StripePaymentProvider(currencyServiceMock.Object, loggerMock.Object);
    }

    private static ICurrencyService CreateCurrencyService()
        => new CurrencyService(Options.Create(new MerchelloSettings
        {
            StoreCurrencyCode = "USD",
            DefaultRounding = MidpointRounding.AwayFromZero
        }));

    private static VaultHarness CreateConfiguredHarness(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> responder,
        string captureMode = "automatic")
    {
        var handler = new StubHttpMessageHandler(responder);
        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("Stripe")).Returns(httpClient);

        var loggerMock = new Mock<ILogger<StripePaymentProvider>>();
        var provider = new StripePaymentProvider(CreateCurrencyService(), loggerMock.Object, factoryMock.Object);
        return new VaultHarness(provider, handler, httpClient, captureMode);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static Dictionary<string, string> ParseFormBody(string? body)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(body))
        {
            return result;
        }

        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx < 0)
            {
                result[Uri.UnescapeDataString(pair.Replace('+', ' '))] = string.Empty;
                continue;
            }

            result[Uri.UnescapeDataString(pair[..idx].Replace('+', ' '))] =
                Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
        }

        return result;
    }

    #region Metadata Tests

    [Fact]
    public void Metadata_SupportsVaultedPayments_IsTrue()
    {
        // Assert
        _provider.Metadata.SupportsVaultedPayments.ShouldBeTrue();
    }

    [Fact]
    public void Metadata_RequiresProviderCustomerId_IsTrue()
    {
        // Assert - Stripe requires Customer object for vaulting
        _provider.Metadata.RequiresProviderCustomerId.ShouldBeTrue();
    }

    [Fact]
    public void Metadata_HasCorrectAlias()
    {
        // Assert
        _provider.Metadata.Alias.ShouldBe("stripe");
    }

    #endregion

    #region CreateVaultSetupSessionAsync Tests

    [Fact]
    public async Task CreateVaultSetupSessionAsync_ReturnsError_WhenNotConfigured()
    {
        // Arrange
        var request = new VaultSetupRequest
        {
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "test@example.com",
            CustomerName = "Test User"
        };

        // Act
        var result = await _provider.CreateVaultSetupSessionAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
        result.ErrorMessage.ShouldContain("configured");
    }

    [Fact]
    public async Task CreateVaultSetupSessionAsync_RequiresCustomerId()
    {
        // Arrange
        var request = new VaultSetupRequest
        {
            CustomerId = Guid.Empty,
            CustomerEmail = "test@example.com"
        };

        // Act
        var result = await _provider.CreateVaultSetupSessionAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CreateVaultSetupSessionAsync_UsesAllowedPaymentMethodTypes_AndDoesNotHijackOtherCustomerByEmail()
    {
        var requestedCustomerId = Guid.NewGuid();
        var otherCustomerId = Guid.NewGuid();

        using var harness = CreateConfiguredHarness((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/customers/search")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"object":"search_result","data":[],"has_more":false}"""));
            }

            if (path == "/v1/customers" && req.Method == HttpMethod.Get)
            {
                // Return one deleted customer and one belonging to a DIFFERENT Merchello customer
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "object": "list",
                  "has_more": false,
                  "data": [
                    { "id": "cus_deleted", "object": "customer", "deleted": true, "email": "shared@example.com" },
                    { "id": "cus_other", "object": "customer", "email": "shared@example.com", "metadata": { "merchelloCustomerId": "{{otherCustomerId}}" } }
                  ]
                }
                """));
            }

            if (path == "/v1/customers" && req.Method == HttpMethod.Post)
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "cus_new_isolated",
                  "object": "customer",
                  "email": "shared@example.com",
                  "metadata": { "merchelloCustomerId": "{{requestedCustomerId}}" }
                }
                """));
            }

            if (path == "/v1/setup_intents" && req.Method == HttpMethod.Post)
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "seti_new_123",
                  "object": "setup_intent",
                  "client_secret": "seti_new_123_secret_abc",
                  "customer": "cus_new_isolated",
                  "status": "requires_payment_method"
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected Stripe request: {req.Method} {req.RequestUri}");
        });

        await harness.ConfigureAsync();

        var result = await harness.Provider.CreateVaultSetupSessionAsync(new VaultSetupRequest
        {
            CustomerId = requestedCustomerId,
            CustomerEmail = "shared@example.com",
            CustomerName = "Shared Email Buyer"
        });

        result.Success.ShouldBeTrue();
        result.ProviderCustomerId.ShouldBe("cus_new_isolated");
        result.SetupSessionId.ShouldBe("seti_new_123");

        // Must NEVER have updated cus_other or cus_deleted
        harness.Handler.Requests.Any(r => r.Uri.AbsolutePath.Contains("cus_other", StringComparison.Ordinal)).ShouldBeFalse();
        harness.Handler.Requests.Any(r => r.Uri.AbsolutePath.Contains("cus_deleted", StringComparison.Ordinal)).ShouldBeFalse();

        // Must use allowed_payment_method_types (Stripe.net 53.2.1 / 2026-11-18.endive), not removed payment_method_types
        var setupIntentReq = harness.Handler.Requests.Single(r => r.Uri.AbsolutePath == "/v1/setup_intents");
        var form = ParseFormBody(setupIntentReq.Body);
        form["allowed_payment_method_types[0]"].ShouldBe("card");
        form.Keys.Any(k => k.StartsWith("payment_method_types", StringComparison.Ordinal)).ShouldBeFalse();
    }

    #endregion

    #region Whose Stripe customer

    [Theory]
    [InlineData("cards", true)]
    [InlineData("cards", false)]
    [InlineData("cards-hosted", true)]
    [InlineData("cards-hosted", false)]
    [InlineData("cards-elements", true)]
    public async Task CreatePaymentSessionAsync_SavesForTheCustomer_OrForTheOrderWhenItGetsTheInvoiceId(string methodAlias, bool isForOrder)
    {
        var invoiceId = Guid.NewGuid();
        var ownerId = isForOrder ? invoiceId : Guid.NewGuid();
        // Stripe has customers with the same address: one without our ID and one of the account
        using var harness = CreateCustomerHarness($$"""{ "id": "cus_account", "object": "customer", "metadata": { "merchelloCustomerId": "{{Guid.NewGuid()}}" } }""");
        await harness.ConfigureAsync();

        var result = await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = methodAlias,
            Amount = 10m,
            Currency = "USD",
            CustomerId = ownerId,
            CustomerEmail = "account@example.com",
            SavePaymentMethod = true,
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var customer = ParseFormBody(harness.Handler.Requests.Single(r => r is { Method.Method: "POST", Uri.AbsolutePath: "/v1/customers" }).Body);
        customer[isForOrder ? "metadata[merchelloInvoiceId]" : "metadata[merchelloCustomerId]"].ShouldBe(ownerId.ToString());
        customer.ContainsKey(isForOrder ? "metadata[merchelloCustomerId]" : "metadata[merchelloInvoiceId]").ShouldBeFalse();
        harness.Handler.Requests.ShouldNotContain(r => r.Uri.AbsolutePath.StartsWith("/v1/customers/cus_"));
        var isRedirect = methodAlias == "cards";
        var session = ParseFormBody(harness.Handler.Requests.Single(r => r.Uri.AbsolutePath == (isRedirect ? "/v1/checkout/sessions" : "/v1/payment_intents")).Body);
        session["customer"].ShouldBe("cus_new");
        session[isRedirect ? "payment_intent_data[setup_future_usage]" : "setup_future_usage"].ShouldBe("off_session");
        session.GetValueOrDefault(isRedirect ? "payment_intent_data[metadata][merchelloMethodKeptFor]" : "metadata[merchelloMethodKeptFor]")
            .ShouldBe(isForOrder ? "order" : null);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_FindsTheCustomerOfTheAccount_BeforeStripeSearchKnowsIt()
    {
        var customerId = Guid.NewGuid();
        using var harness = CreateCustomerHarness($$"""{ "id": "cus_account", "object": "customer", "metadata": { "merchelloCustomerId": "{{customerId}}" } }""");
        await harness.ConfigureAsync();

        await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "cards-hosted",
            Amount = 10m,
            Currency = "USD",
            CustomerId = customerId,
            CustomerEmail = "account@example.com",
            SavePaymentMethod = true,
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        ParseFormBody(harness.Handler.Requests.Single(r => r.Uri.AbsolutePath == "/v1/payment_intents").Body)["customer"].ShouldBe("cus_account");
        harness.Handler.Requests.ShouldNotContain(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.StartsWith("/v1/customers"));
    }

    [Theory]
    [InlineData(true, null, "order")]
    [InlineData(false, "order", "")]
    [InlineData(false, null, null)]
    public async Task UpdatePaymentSessionVaultAsync_RemembersWhomTheCardIsKeptFor(bool isForOrder, string? before, string? after)
    {
        var invoiceId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        using var harness = CreateCustomerHarness(
            $$"""{ "id": "cus_account", "object": "customer", "metadata": { "merchelloCustomerId": "{{customerId}}" } }""",
            $$"""{ "invoiceId": "{{invoiceId}}"{{(before == null ? "" : $", \"merchelloMethodKeptFor\": \"{before}\"")}} }""");
        await harness.ConfigureAsync();

        var result = await harness.Provider.UpdatePaymentSessionVaultAsync(new PaymentSessionVaultUpdateRequest
        {
            InvoiceId = invoiceId,
            SessionId = "pi_1",
            MethodAlias = "cards",
            SavePaymentMethod = true,
            CustomerId = isForOrder ? invoiceId : customerId,
            CustomerEmail = "account@example.com"
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var update = ParseFormBody(harness.Handler.Requests.Single(r => r is { Method.Method: "POST", Uri.AbsolutePath: "/v1/payment_intents/pi_1" }).Body);
        update["customer"].ShouldBe(isForOrder ? "cus_new" : "cus_account");
        update.GetValueOrDefault("metadata[merchelloMethodKeptFor]").ShouldBe(after);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessPaymentAsync_SaysThatACardIsForOneOrderOnly(bool isKeptForOrder)
    {
        var invoiceId = Guid.NewGuid();
        var customerId = isKeptForOrder ? invoiceId : Guid.NewGuid();
        using var harness = CreateConfiguredHarness((req, _, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, req.RequestUri!.AbsolutePath.StartsWith("/v1/payment_methods")
            ? """{ "id": "pm_1", "object": "payment_method", "type": "card", "customer": "cus_1", "card": { "brand": "visa", "last4": "4242", "exp_month": 1, "exp_year": 2040 } }"""
            : $$"""
              {
                "id": "pi_1", "object": "payment_intent", "amount": 1000, "amount_received": 1000, "currency": "usd", "status": "succeeded",
                "customer": "cus_1", "payment_method": "pm_1",
                "metadata": { "invoiceId": "{{invoiceId}}"{{(isKeptForOrder ? ", \"merchelloMethodKeptFor\": \"order\"" : "")}} }
              }
              """)));
        await harness.ConfigureAsync();

        var result = await harness.Provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            MethodAlias = "cards",
            PaymentMethodToken = "pi_1",
            Amount = 10m,
            CurrencyCode = "USD",
            CustomerId = customerId,
            CustomerEmail = "account@example.com",
            SavePaymentMethod = true
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var card = result.VaultedMethodDetails.ShouldNotBeNull();
        card.ProviderMethodId.ShouldBe("pm_1");
        card.ProviderCustomerId.ShouldBe("cus_1");
        card.IsForOrderOnly.ShouldBe(isKeptForOrder);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessPaymentAsync_OfAFreeTrial_SaysThatACardIsForOneOrderOnly(bool isKeptForOrder)
    {
        var invoiceId = Guid.NewGuid();
        using var harness = CreateConfiguredHarness((_, _, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
            {
              "id": "seti_1", "object": "setup_intent", "status": "succeeded", "customer": "cus_1",
              "payment_method": { "id": "pm_1", "object": "payment_method", "type": "card", "customer": "cus_1", "card": { "brand": "visa", "last4": "4242", "exp_month": 1, "exp_year": 2040 } },
              "metadata": { "invoiceId": "{{invoiceId}}"{{(isKeptForOrder ? ", \"merchelloMethodKeptFor\": \"order\"" : "")}} }
            }
            """)));
        await harness.ConfigureAsync();

        // The return knows only the customer of the order
        var result = await harness.Provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            MethodAlias = "cards",
            PaymentMethodToken = "seti_1",
            Amount = 0m,
            CurrencyCode = "USD",
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "account@example.com",
            SavePaymentMethod = true
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.VaultedMethodDetails.ShouldNotBeNull().IsForOrderOnly.ShouldBe(isKeptForOrder);
    }

    /// <summary>Search finds nothing. The list by email has a customer without our ID, and this one.</summary>
    private static VaultHarness CreateCustomerHarness(string customerWithSameEmail, string intentMetadata = "{}") =>
        CreateConfiguredHarness((req, _, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, (req.Method.Method, req.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/v1/customers/search") => """{ "object": "search_result", "has_more": false, "data": [] }""",
            ("GET", "/v1/customers") => $$"""
                {
                  "object": "list", "has_more": false,
                  "data": [ { "id": "cus_without_id", "object": "customer", "metadata": {} }, {{customerWithSameEmail}} ]
                }
                """,
            ("POST", "/v1/customers") => """{ "id": "cus_new", "object": "customer" }""",
            ("POST", "/v1/checkout/sessions") => """{ "id": "cs_1", "object": "checkout.session", "url": "https://checkout.stripe.com/c/pay/cs_1" }""",
            var (_, path) when path.StartsWith("/v1/payment_intents", StringComparison.Ordinal) => $$"""
                {
                  "id": "pi_1", "object": "payment_intent", "client_secret": "pi_1_secret_x", "amount": 1000, "currency": "usd",
                  "status": "requires_payment_method", "metadata": {{intentMetadata}}
                }
                """,
            var other => throw new InvalidOperationException($"Unexpected request: {other}")
        })));

    #endregion

    #region ConfirmVaultSetupAsync Tests

    [Fact]
    public async Task ConfirmVaultSetupAsync_ReturnsError_WhenNotConfigured()
    {
        // Arrange
        var request = new VaultConfirmRequest
        {
            CustomerId = Guid.NewGuid(),
            SetupSessionId = "seti_test123"
        };

        // Act
        var result = await _provider.ConfirmVaultSetupAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_RequiresSetupSessionId()
    {
        // Arrange
        var request = new VaultConfirmRequest
        {
            CustomerId = Guid.NewGuid(),
            SetupSessionId = string.Empty
        };

        // Act
        var result = await _provider.ConfirmVaultSetupAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_RequiresCustomerId()
    {
        var result = await _provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = Guid.Empty,
            SetupSessionId = "seti_test123"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("CustomerId");
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_RejectsMismatchedMerchelloCustomerId_PreventingIdor()
    {
        var attackerCustomerId = Guid.NewGuid();
        var victimCustomerId = Guid.NewGuid();

        using var harness = CreateConfiguredHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            $$"""
            {
              "id": "seti_victim",
              "object": "setup_intent",
              "status": "succeeded",
              "customer": "cus_victim",
              "metadata": { "merchelloCustomerId": "{{victimCustomerId}}" },
              "payment_method": {
                "id": "pm_victim_card",
                "object": "payment_method",
                "type": "card",
                "card": { "brand": "visa", "last4": "4242", "exp_month": 12, "exp_year": 2030 }
              }
            }
            """)));

        await harness.ConfigureAsync();

        var result = await harness.Provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = attackerCustomerId,
            SetupSessionId = "seti_victim",
            PaymentMethodToken = "pm_should_not_confirm"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("customer");
        // Must fail closed before any confirm call
        harness.Handler.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_RejectsMismatchedProviderCustomerId()
    {
        var customerId = Guid.NewGuid();

        using var harness = CreateConfiguredHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            $$"""
            {
              "id": "seti_mismatch_cus",
              "object": "setup_intent",
              "status": "succeeded",
              "customer": "cus_actual",
              "metadata": { "merchelloCustomerId": "{{customerId}}" },
              "payment_method": {
                "id": "pm_card",
                "object": "payment_method",
                "type": "card",
                "card": { "brand": "visa", "last4": "4242", "exp_month": 12, "exp_year": 2030 }
              }
            }
            """)));

        await harness.ConfigureAsync();

        var result = await harness.Provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = customerId,
            SetupSessionId = "seti_mismatch_cus",
            ProviderCustomerId = "cus_expected"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage.ShouldContain("Stripe customer");
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_WithNonCardPaymentMethod_ReturnsNullSafeDisplayLabel()
    {
        var customerId = Guid.NewGuid();

        using var harness = CreateConfiguredHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            $$"""
            {
              "id": "seti_sepa",
              "object": "setup_intent",
              "status": "succeeded",
              "customer": "cus_123",
              "metadata": { "merchelloCustomerId": "{{customerId}}" },
              "payment_method": {
                "id": "pm_sepa_1",
                "object": "payment_method",
                "type": "sepa_debit"
              }
            }
            """)));

        await harness.ConfigureAsync();

        var result = await harness.Provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = customerId,
            SetupSessionId = "seti_sepa",
            ProviderCustomerId = "cus_123"
        });

        result.Success.ShouldBeTrue();
        result.MethodType.ShouldBe(SavedPaymentMethodType.Other);
        result.DisplayLabel.ShouldBe("sepa_debit");
        result.CardBrand.ShouldBeNull();
        result.Last4.ShouldBeNull();
        result.ExtendedData.ShouldBeNull();
    }

    #endregion

    #region ChargeVaultedMethodAsync Tests

    [Fact]
    public async Task ChargeVaultedMethodAsync_ReturnsError_WhenNotConfigured()
    {
        // Arrange
        var request = new ChargeVaultedMethodRequest
        {
            InvoiceId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            ProviderMethodId = "pm_test123",
            ProviderCustomerId = "cus_test456",
            Amount = 100m,
            CurrencyCode = "USD"
        };

        // Act
        var result = await _provider.ChargeVaultedMethodAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task ChargeVaultedMethodAsync_RequiresProviderMethodId()
    {
        // Arrange
        var request = new ChargeVaultedMethodRequest
        {
            InvoiceId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            ProviderMethodId = string.Empty,
            Amount = 100m,
            CurrencyCode = "USD"
        };

        // Act
        var result = await _provider.ChargeVaultedMethodAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ChargeVaultedMethodAsync_WhenSucceededWithUnderpayment_ReturnsAmountMismatchFailure()
    {
        var invoiceId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        using var harness = CreateConfiguredHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "pi_underpaid",
              "object": "payment_intent",
              "amount": 10000,
              "amount_received": 5000,
              "currency": "usd",
              "status": "succeeded"
            }
            """)));

        await harness.ConfigureAsync();

        var result = await harness.Provider.ChargeVaultedMethodAsync(new ChargeVaultedMethodRequest
        {
            InvoiceId = invoiceId,
            CustomerId = customerId,
            ProviderMethodId = "pm_123",
            ProviderCustomerId = "cus_123",
            Amount = 100m,
            CurrencyCode = "USD"
        });

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe("amount_mismatch");
    }

    [Fact]
    public async Task ChargeVaultedMethodAsync_InManualCaptureMode_ReturnsAuthorizedAndMergesMetadata()
    {
        var invoiceId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        using var harness = CreateConfiguredHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "pi_manual_auth",
              "object": "payment_intent",
              "amount": 7500,
              "amount_received": 0,
              "currency": "usd",
              "status": "requires_capture"
            }
            """)), captureMode: "manual");

        await harness.ConfigureAsync();

        var result = await harness.Provider.ChargeVaultedMethodAsync(new ChargeVaultedMethodRequest
        {
            InvoiceId = invoiceId,
            CustomerId = customerId,
            ProviderMethodId = "pm_123",
            ProviderCustomerId = "cus_123",
            Amount = 75m,
            CurrencyCode = "USD",
            Metadata = new Dictionary<string, string>
            {
                ["orderType"] = "post-purchase",
                ["invoiceId"] = Guid.NewGuid().ToString() // Core key must remain protected
            }
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Authorized);
        result.TransactionId.ShouldBe("pi_manual_auth");
        result.Amount.ShouldBe(75m);

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["capture_method"].ShouldBe("manual");
        form["metadata[orderType]"].ShouldBe("post-purchase");
        form["metadata[invoiceId]"].ShouldBe(invoiceId.ToString());
        form["metadata[merchelloCustomerId]"].ShouldBe(customerId.ToString());
    }

    #endregion

    #region DeleteVaultedMethodAsync Tests

    [Fact]
    public async Task DeleteVaultedMethodAsync_ReturnsFalse_WhenNotConfigured()
    {
        // Act
        var result = await _provider.DeleteVaultedMethodAsync("pm_test123", "cus_test456");

        // Assert
        result.ShouldBeFalse();
    }

    #endregion

    private sealed class VaultHarness(
        StripePaymentProvider provider,
        StubHttpMessageHandler handler,
        HttpClient httpClient,
        string captureMode) : IDisposable
    {
        public StripePaymentProvider Provider { get; } = provider;
        public StubHttpMessageHandler Handler { get; } = handler;

        public ValueTask ConfigureAsync()
            => Provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
            {
                ["secretKey"] = "sk_test_vault",
                ["publishableKey"] = "pk_test_vault",
                ["webhookSecret"] = "whsec_vault",
                ["captureMode"] = captureMode
            }));

        public void Dispose()
        {
            httpClient.Dispose();
            Handler.Dispose();
        }
    }

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? Body);

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, body));
            return await responder(request, body, cancellationToken);
        }
    }
}
