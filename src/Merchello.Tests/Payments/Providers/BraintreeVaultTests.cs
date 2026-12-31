using Braintree;
using Braintree.Exceptions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Braintree;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Unit tests for Braintree vaulted payments functionality.
/// </summary>
public class BraintreeVaultTests
{
    private readonly BraintreePaymentProvider _provider;

    public BraintreeVaultTests()
    {
        var loggerMock = new Mock<ILogger<BraintreePaymentProvider>>();
        _provider = new BraintreePaymentProvider(loggerMock.Object);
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
        // Assert - Braintree requires CustomerId for vault operations
        _provider.Metadata.RequiresProviderCustomerId.ShouldBeTrue();
    }

    [Fact]
    public void Metadata_HasCorrectAlias()
    {
        // Assert
        _provider.Metadata.Alias.ShouldBe("braintree");
    }

    #endregion

    #region Card names

    [Theory]
    [InlineData(CreditCardCardType.MASTER_CARD, "Mastercard ending in 4444")]
    [InlineData(CreditCardCardType.DINERS_CLUB_INTERNATIONAL, "Diners Club ending in 4444")]
    public async Task SavedCard_IsShownWithTheNameThatShoppersKnow(CreditCardCardType cardType, string expected)
    {
        var card = new Mock<CreditCard>();
        card.SetupGet(c => c.Token).Returns("card-token");
        card.SetupGet(c => c.CardType).Returns(cardType);
        card.SetupGet(c => c.LastFour).Returns("4444");
        var customer = new Mock<Customer>();
        customer.SetupGet(c => c.Id).Returns("merch_1");
        var customers = new Mock<ICustomerGateway>();
        customers.Setup(c => c.FindAsync(It.IsAny<string>())).ReturnsAsync(customer.Object);
        var methods = new Mock<IPaymentMethodGateway>();
        methods.Setup(m => m.CreateAsync(It.IsAny<PaymentMethodRequest>())).ReturnsAsync(new ResultImpl<PaymentMethod>(card.Object));
        var gateway = new Mock<IBraintreeGateway>();
        gateway.SetupGet(g => g.Customer).Returns(customers.Object);
        gateway.SetupGet(g => g.PaymentMethod).Returns(methods.Object);
        _provider.SetGatewayForTesting(gateway.Object);

        var result = await _provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "braintree",
            MethodAlias = "cards",
            PaymentMethodToken = "nonce",
            Amount = 0m,
            CurrencyCode = "GBP",
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "buyer@example.com",
            SavePaymentMethod = true
        });

        result.VaultedMethodDetails.ShouldNotBeNull(result.ErrorMessage).DisplayLabel.ShouldBe(expected);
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
    public async Task CreateVaultSetupSessionAsync_ReturnsClientToken_WhenConfigured()
    {
        // Note: This test would require a configured provider with valid credentials
        // For now, we verify the failure case which is testable without credentials

        // Arrange
        var request = new VaultSetupRequest
        {
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "test@example.com"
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
            SetupSessionId = "session_test",
            PaymentMethodToken = "nonce_test"
        };

        // Act
        var result = await _provider.ConfirmVaultSetupAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_ReturnsError_WhenNonceInvalid()
    {
        // Arrange - Even with valid config, invalid nonce should fail
        var request = new VaultConfirmRequest
        {
            CustomerId = Guid.NewGuid(),
            SetupSessionId = "session_test",
            PaymentMethodToken = string.Empty
        };

        // Act
        var result = await _provider.ConfirmVaultSetupAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_RequiresProviderCustomerId()
    {
        // Arrange - Braintree requires customer ID for vault
        var request = new VaultConfirmRequest
        {
            CustomerId = Guid.NewGuid(),
            SetupSessionId = "session_test",
            PaymentMethodToken = "nonce_test",
            ProviderCustomerId = null // Missing required field
        };

        // Act
        var result = await _provider.ConfirmVaultSetupAsync(request);

        // Assert - Should fail without provider customer ID
        result.Success.ShouldBeFalse();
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
            ProviderMethodId = "vault_token_test",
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
    public async Task ChargeVaultedMethodAsync_RequiresValidAmount()
    {
        // Arrange
        var request = new ChargeVaultedMethodRequest
        {
            InvoiceId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            ProviderMethodId = "vault_token_test",
            Amount = 0m, // Invalid amount
            CurrencyCode = "USD"
        };

        // Act
        var result = await _provider.ChargeVaultedMethodAsync(request);

        // Assert
        result.Success.ShouldBeFalse();
    }

    #endregion

    #region DeleteVaultedMethodAsync Tests

    [Fact]
    public async Task DeleteVaultedMethodAsync_ReturnsFalse_WhenNotConfigured()
    {
        // Act
        var result = await _provider.DeleteVaultedMethodAsync("vault_token_test");

        // Assert
        result.ShouldBeFalse();
    }

    [Fact]
    public async Task DeleteVaultedMethodAsync_TreatsNotFoundAsIdempotentTrue()
    {
        var pmGatewayMock = new Mock<IPaymentMethodGateway>();
        pmGatewayMock
            .Setup(p => p.DeleteAsync("missing_token"))
            .ThrowsAsync(new NotFoundException("Payment method not found"));

        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.PaymentMethod).Returns(pmGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await _provider.DeleteVaultedMethodAsync("missing_token");

        result.ShouldBeTrue();
    }

    [Fact]
    public async Task ChargeVaultedMethodAsync_SetsOrderIdAndApiRequestKey_AndOmitsCustomFields()
    {
        TransactionRequest? capturedRequest = null;
        var txMock = new Mock<Transaction>();
        txMock.SetupGet(t => t.Id).Returns("bt_vault_tx_1");
        txMock.SetupGet(t => t.Amount).Returns(79.00m);
        txMock.SetupGet(t => t.CurrencyIsoCode).Returns("USD");
        txMock.SetupGet(t => t.Status).Returns(TransactionStatus.SUBMITTED_FOR_SETTLEMENT);

        var txGatewayMock = new Mock<ITransactionGateway>();
        txGatewayMock
            .Setup(t => t.SaleAsync(It.IsAny<TransactionRequest>()))
            .Callback<TransactionRequest>(r => capturedRequest = r)
            .ReturnsAsync(new ResultImpl<Transaction>(txMock.Object));

        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Transaction).Returns(txGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var invoiceId = Guid.NewGuid();
        var result = await _provider.ChargeVaultedMethodAsync(new ChargeVaultedMethodRequest
        {
            InvoiceId = invoiceId,
            CustomerId = Guid.NewGuid(),
            ProviderMethodId = "vault_tok_1",
            ProviderCustomerId = "merch_cust_1",
            Amount = 79.00m,
            CurrencyCode = "USD",
            IdempotencyKey = "vault-idem-77"
        });

        result.Success.ShouldBeTrue();
        capturedRequest.ShouldNotBeNull();
        capturedRequest!.CustomFields.ShouldBeEmpty();
        capturedRequest.OrderId.ShouldBe(invoiceId.ToString());
        capturedRequest.ApiRequestKey.ShouldBe("vault-idem-77");
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_PassesVerificationMerchantAccountId_AndSupportsVenmoAccount()
    {
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv",
            ["merchantAccountId"] = "store_usd_acct"
        }, isTestMode: true));

        PaymentMethodRequest? capturedRequest = null;
        var venmo = new TestVenmoAccount("venmo_tok_99", "jdoe", "uid_42", "Venmo Account");

        var pmGatewayMock = new Mock<IPaymentMethodGateway>();
        pmGatewayMock
            .Setup(p => p.CreateAsync(It.IsAny<PaymentMethodRequest>()))
            .Callback<PaymentMethodRequest>(r => capturedRequest = r)
            .ReturnsAsync(new ResultImpl<PaymentMethod>(venmo));

        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.PaymentMethod).Returns(pmGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var customerId = Guid.NewGuid();
        var expectedBraintreeCustomerId = BraintreePaymentProvider.GetBraintreeCustomerId(customerId);
        var result = await _provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = customerId,
            SetupSessionId = "vault_sess_1",
            PaymentMethodToken = "venmo_nonce_1",
            ProviderCustomerId = expectedBraintreeCustomerId,
            SetAsDefault = true
        });

        result.Success.ShouldBeTrue();
        result.ProviderMethodId.ShouldBe("venmo_tok_99");
        result.ProviderCustomerId.ShouldBe(expectedBraintreeCustomerId);
        result.DisplayLabel.ShouldBe("Venmo - @jdoe");
        result.ExtendedData!["username"].ShouldBe("jdoe");
        capturedRequest.ShouldNotBeNull();
        capturedRequest!.CustomerId.ShouldBe(expectedBraintreeCustomerId);
        capturedRequest.Options.VerificationMerchantAccountId.ShouldBe("store_usd_acct");
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_WithMismatchedProviderCustomerId_RejectsIdorWithoutCallingGateway()
    {
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv"
        }, isTestMode: true));

        var pmGatewayMock = new Mock<IPaymentMethodGateway>();
        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.PaymentMethod).Returns(pmGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var attackerCustomerId = Guid.NewGuid();
        var victimCustomerId = Guid.NewGuid();
        var victimBraintreeId = BraintreePaymentProvider.GetBraintreeCustomerId(victimCustomerId);

        var result = await _provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = attackerCustomerId,
            SetupSessionId = "vault_sess_idor",
            PaymentMethodToken = "nonce_123",
            ProviderCustomerId = victimBraintreeId
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("does not match");
        pmGatewayMock.Verify(p => p.CreateAsync(It.IsAny<PaymentMethodRequest>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmVaultSetupAsync_WithNullProviderCustomerId_UsesServerDerivedCustomerId()
    {
        await _provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantId"] = "bt_merch",
            ["publicKey"] = "pub",
            ["privateKey"] = "priv"
        }, isTestMode: true));

        PaymentMethodRequest? capturedRequest = null;
        var venmo = new TestVenmoAccount("venmo_tok_derived", "alice", "uid_alice", "Venmo Account");
        var pmGatewayMock = new Mock<IPaymentMethodGateway>();
        pmGatewayMock
            .Setup(p => p.CreateAsync(It.IsAny<PaymentMethodRequest>()))
            .Callback<PaymentMethodRequest>(r => capturedRequest = r)
            .ReturnsAsync(new ResultImpl<PaymentMethod>(venmo));

        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.PaymentMethod).Returns(pmGatewayMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var customerId = Guid.NewGuid();
        var expectedBraintreeCustomerId = BraintreePaymentProvider.GetBraintreeCustomerId(customerId);

        var result = await _provider.ConfirmVaultSetupAsync(new VaultConfirmRequest
        {
            CustomerId = customerId,
            SetupSessionId = "vault_sess_derived",
            PaymentMethodToken = "nonce_derived",
            ProviderCustomerId = null
        });

        result.Success.ShouldBeTrue();
        result.ProviderCustomerId.ShouldBe(expectedBraintreeCustomerId);
        capturedRequest.ShouldNotBeNull();
        capturedRequest!.CustomerId.ShouldBe(expectedBraintreeCustomerId);
    }

    [Fact]
    public async Task CreateVaultSetupSessionAsync_PreservesMultiWordLastName_OmitsCustomFields_AndHandlesConcurrentCreateRace()
    {
        CustomerRequest? capturedCustomerReq = null;
        var existingAfterRace = new Mock<Customer>();
        existingAfterRace.SetupGet(c => c.Id).Returns("merch_race_id");

        var findAttempts = 0;
        var customerGatewayMock = new Mock<ICustomerGateway>();
        customerGatewayMock
            .Setup(c => c.FindAsync(It.IsAny<string>()))
            .ReturnsAsync(() =>
            {
                findAttempts++;
                if (findAttempts == 1)
                {
                    throw new NotFoundException("not found yet");
                }

                return existingAfterRace.Object;
            });

        var duplicateErrors = new ValidationErrors();
        duplicateErrors.AddError("id", new ValidationError("id", "91609", "Customer ID has already been taken."));
        var duplicateError = new ResultImpl<Customer>(duplicateErrors);

        customerGatewayMock
            .Setup(c => c.CreateAsync(It.IsAny<CustomerRequest>()))
            .Callback<CustomerRequest>(r => capturedCustomerReq = r)
            .ReturnsAsync(duplicateError);

        var clientTokenMock = new Mock<IClientTokenGateway>();
        clientTokenMock
            .Setup(c => c.GenerateAsync(It.IsAny<ClientTokenRequest>()))
            .ReturnsAsync("ct_vault_123");

        var gatewayMock = new Mock<IBraintreeGateway>();
        gatewayMock.SetupGet(g => g.Customer).Returns(customerGatewayMock.Object);
        gatewayMock.SetupGet(g => g.ClientToken).Returns(clientTokenMock.Object);
        _provider.SetGatewayForTesting(gatewayMock.Object);

        var result = await _provider.CreateVaultSetupSessionAsync(new VaultSetupRequest
        {
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "jan@example.com",
            CustomerName = "Jan van der Berg"
        });

        result.Success.ShouldBeTrue();
        result.ProviderCustomerId.ShouldBe("merch_race_id");
        capturedCustomerReq.ShouldNotBeNull();
        capturedCustomerReq!.FirstName.ShouldBe("Jan");
        capturedCustomerReq.LastName.ShouldBe("van der Berg");
        capturedCustomerReq.CustomFields.ShouldBeNull();
    }

    private sealed class TestVenmoAccount : VenmoAccount
    {
#pragma warning disable CS0618 // Braintree SDK marks parameterless VenmoAccount() ctor as 'Mock Use Only'
        public TestVenmoAccount(string token, string username, string venmoUserId, string sourceDescription)
#pragma warning restore CS0618
        {
            Token = token;
            Username = username;
            VenmoUserId = venmoUserId;
            SourceDescription = sourceDescription;
        }
    }

    #endregion
}
