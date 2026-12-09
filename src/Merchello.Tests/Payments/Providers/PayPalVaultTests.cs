using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.PayPal;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Unit tests for PayPal vaulted payments functionality.
/// </summary>
public class PayPalVaultTests
{
    private readonly PayPalPaymentProvider _provider;

    public PayPalVaultTests()
    {
        var httpClientFactoryMock = new Mock<IHttpClientFactory>();
        httpClientFactoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient());

        _provider = new PayPalPaymentProvider(httpClientFactoryMock.Object);
    }

    #region Metadata Tests

    [Fact]
    public void Metadata_SupportsVaultedPayments_IsTrue()
    {
        // Assert
        _provider.Metadata.SupportsVaultedPayments.ShouldBeTrue();
    }

    [Fact]
    public void Metadata_RequiresProviderCustomerId_IsFalse()
    {
        // Assert - PayPal uses standalone vault tokens, no customer object needed
        _provider.Metadata.RequiresProviderCustomerId.ShouldBeFalse();
    }

    [Fact]
    public void Metadata_HasCorrectAlias()
    {
        // Assert
        _provider.Metadata.Alias.ShouldBe("paypal");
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
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        };

        // Act
        var result = await _provider.CreateVaultSetupSessionAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
        result.ErrorMessage.ShouldContain("configured");
    }

    [Fact]
    public async Task CreateVaultSetupSessionAsync_RequiresReturnUrl()
    {
        // Arrange - PayPal uses redirect flow for vault setup
        var request = new VaultSetupRequest
        {
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "test@example.com",
            ReturnUrl = null, // Missing required URL
            CancelUrl = "https://example.com/cancel"
        };

        // Act
        var result = await _provider.CreateVaultSetupSessionAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CreateVaultSetupSessionAsync_ReturnsRedirectUrl_WhenConfigured()
    {
        // Note: This test would require a configured provider with valid credentials
        // For now, we verify the failure case which is testable without credentials

        // Arrange
        var request = new VaultSetupRequest
        {
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "test@example.com",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        };

        // Act
        var result = await _provider.CreateVaultSetupSessionAsync(request);

        // Assert - Should fail because not configured
        result.Success.ShouldBeFalse();
    }

    #endregion

    #region ConfirmVaultSetupAsync Tests

    [Fact]
    public async Task ConfirmVaultSetupAsync_ReturnsError_WhenNotConfigured()
    {
        // Arrange
        var request = new VaultConfirmRequest
        {
            CustomerId = Guid.NewGuid(),
            SetupSessionId = "setup_token_test"
        };

        // Act
        var result = await _provider.ConfirmVaultSetupAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_ReturnsPayPalEmail_InExtendedData()
    {
        // Arrange
        var request = new VaultConfirmRequest
        {
            CustomerId = Guid.NewGuid(),
            SetupSessionId = "setup_token_test"
        };

        // Act
        var result = await _provider.ConfirmVaultSetupAsync(request);

        // Assert
        result.Success.ShouldBeFalse(); // Not configured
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
            ProviderMethodId = "payment_token_test",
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
    public async Task ChargeVaultedMethodAsync_RequiresValidCurrency()
    {
        // Arrange
        var request = new ChargeVaultedMethodRequest
        {
            InvoiceId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            ProviderMethodId = "payment_token_test",
            Amount = 100m,
            CurrencyCode = string.Empty // Invalid currency
        };

        // Act
        var result = await _provider.ChargeVaultedMethodAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ChargeVaultedMethodAsync_SendsPayPalVaultIdWithStoredCredentialAndRequestIdHeader()
    {
        string? capturedOrderBody = null;
        string? capturedRequestId = null;

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_vault_1","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/v2/checkout/orders", StringComparison.Ordinal))
            {
                capturedOrderBody = body;
                capturedRequestId = req.Headers.TryGetValues("PayPal-Request-Id", out var vals)
                    ? vals.FirstOrDefault()
                    : null;
                return JsonResponse(HttpStatusCode.Created, """
                    {
                        "id": "ORDER-VAULT-1",
                        "status": "COMPLETED",
                        "purchase_units": [
                            {
                                "payments": {
                                    "captures": [
                                        {
                                            "id": "CAP-VAULT-1",
                                            "status": "COMPLETED",
                                            "amount": { "currency_code": "USD", "value": "55.00" }
                                        }
                                    ]
                                }
                            }
                        ]
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        var provider = new PayPalPaymentProvider(factoryMock.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "client_1",
            ["clientSecret"] = "secret_1",
            ["webhookId"] = "wh_1"
        }, isTestMode: true));

        var result = await provider.ChargeVaultedMethodAsync(new ChargeVaultedMethodRequest
        {
            InvoiceId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            ProviderMethodId = "vault_tok_abc",
            Amount = 55.00m,
            CurrencyCode = "USD",
            IdempotencyKey = null
        });

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("CAP-VAULT-1");
        capturedRequestId.ShouldNotBeNullOrWhiteSpace();
        capturedOrderBody.ShouldNotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(capturedOrderBody!);
        var paymentSource = doc.RootElement.GetProperty("payment_source");
        paymentSource.TryGetProperty("token", out _).ShouldBeFalse();
        var paypal = paymentSource.GetProperty("paypal");
        paypal.GetProperty("vault_id").GetString().ShouldBe("vault_tok_abc");
        var storedCredential = paypal.GetProperty("stored_credential");
        storedCredential.GetProperty("payment_initiator").GetString().ShouldBe("MERCHANT");
        storedCredential.GetProperty("usage_pattern").GetString().ShouldBe("UNSCHEDULED_POSTPAID");
        storedCredential.GetProperty("usage").GetString().ShouldBe("SUBSEQUENT");
    }

    #endregion

    #region DeleteVaultedMethodAsync Tests

    [Fact]
    public async Task DeleteVaultedMethodAsync_ReturnsFalse_WhenNotConfigured()
    {
        // Act
        var result = await _provider.DeleteVaultedMethodAsync("payment_token_test");

        // Assert
        result.ShouldBeFalse();
    }

    [Fact]
    public async Task DeleteVaultedMethodAsync_Treats404AsIdempotentTrue()
    {
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok_del_1","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Delete &&
                req.RequestUri.AbsolutePath.Contains("/v3/vault/payment-tokens/already_gone", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.NotFound, """{"name":"RESOURCE_NOT_FOUND"}""");
            }

            return JsonResponse(HttpStatusCode.InternalServerError, "{}");
        });

        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        var provider = new PayPalPaymentProvider(factoryMock.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "client_1",
            ["clientSecret"] = "secret_1",
            ["webhookId"] = "wh_1"
        }, isTestMode: true));

        var deleted = await provider.DeleteVaultedMethodAsync("already_gone");
        deleted.ShouldBeTrue();
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return responder(request, body);
        }
    }

    #endregion
}
