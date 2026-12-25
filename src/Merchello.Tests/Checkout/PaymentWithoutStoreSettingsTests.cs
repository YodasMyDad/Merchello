using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The store settings cannot be read when a shopper pays. Nothing is sent to the gateway, so nothing may stay open on the
/// invoice: the next click must go through.
/// </summary>
[Collection("Integration Tests")]
public class PaymentWithoutStoreSettingsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly CheckoutPaymentTestDriver _shopper;
    private readonly Mock<IMerchelloStoreSettingsService> _settings = new();
    private readonly PaymentService _payments;
    private bool _isUnreadable = true;

    public PaymentWithoutStoreSettingsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _shopper = new CheckoutPaymentTestDriver(fixture);
        var readable = fixture.GetService<IMerchelloStoreSettingsService>();
        _settings
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) => _isUnreadable
                ? Task.FromException<MerchelloStoreRuntimeSettings>(new InvalidOperationException("The database does not answer."))
                : readable.GetRuntimeSettingsAsync(token));
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.GetService<IServiceProvider>(), _settings.Object);
        _shopper.Gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        _shopper.Gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "cards", DisplayName = "Card", IntegrationType = PaymentIntegrationType.HostedFields },
            new PaymentMethodDefinition
            {
                Alias = "applepay",
                DisplayName = "Apple Pay",
                IntegrationType = PaymentIntegrationType.HostedFields,
                IsExpressCheckout = true
            }
        ]);
        _shopper.Gateway
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Completed("txn_1", 100m));
        _shopper.Gateway
            .Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ExpressCheckoutResult.Completed("txn_1", 100m));
        _shopper.GatewayAnswers(PaymentResult.Completed("txn_1", 100m));
    }

    [Fact]
    public async Task Card_NothingStaysOpen_AndTheNextClickPays()
    {
        var invoice = await OpenInvoiceAsync();
        var request = new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            PaymentMethodToken = "tok_1",
            Amount = 100m,
            IdempotencyKey = "pay_card"
        };

        var first = await _payments.ProcessPaymentAsync(request);

        first.ResultObject!.PaymentResult.ShouldNotBeNull().WasNotSent.ShouldBeTrue();
        await ShouldHaveNothingOpenAsync(invoice.Id);
        _isUnreadable = false;
        (await _payments.ProcessPaymentAsync(request)).Success.ShouldBeTrue();
        await ShouldBePaidOnceAsync(invoice.Id);
    }

    /// <summary>
    /// The work after the payment uses the settings of the invoice's store, so those must be readable, whatever store the
    /// request came in for.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvoiceOfAnotherStore_ItsOwnSettingsCount(bool isInvoiceStoreUnreadable)
    {
        var requestStoreId = Guid.NewGuid();
        var invoiceStoreId = Guid.NewGuid();
        var invoice = await OpenInvoiceAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).StoreId = invoiceStoreId;
            await db.SaveChangesAsync();
        }

        var storeContext = new StoreContext();
        var unreadableStoreId = isInvoiceStoreUnreadable ? invoiceStoreId : requestStoreId;
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .Returns(() => storeContext.CurrentStoreId == unreadableStoreId
                ? Task.FromException<MerchelloStoreRuntimeSettings>(new StoreSettingsUnavailableException("unreadable", new InvalidOperationException()))
                : Task.FromResult<MerchelloStoreRuntimeSettings>(null!));
        var ledger = new PaymentAttemptLedger(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.PaymentProviderManagerMock.Object,
            NullLogger.Instance,
            settings.Object,
            storeContext);

        using var requestStore = storeContext.BeginScope(requestStoreId, "other", isDefaultStore: false);
        var claim = await ledger.StartAsync(
            new PaymentAttemptRequest { InvoiceId = invoice.Id, ProviderAlias = "stripe", Key = "pay_1", IsClientKey = true },
            CancellationToken.None);

        (claim.Refusal != null).ShouldBe(isInvoiceStoreUnreadable);
        (claim.Attempt != null).ShouldBe(!isInvoiceStoreUnreadable);
        storeContext.CurrentStoreId.ShouldBe(requestStoreId);
    }

    /// <summary>The shopper comes back from the bank, so the money may have moved. That is never "nothing was charged".</summary>
    [Fact]
    public async Task ReturnFromTheBank_StaysUnclear_AndTheNextLookPays()
    {
        var invoice = await OpenInvoiceAsync();
        var request = new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            SessionId = "pi_1",
            Amount = 100m,
            IsConfirmation = true
        };

        var first = (await _payments.ProcessPaymentAsync(request)).ResultObject!.PaymentResult.ShouldNotBeNull();

        first.IsTransientFailure.ShouldBeTrue();
        first.WasNotSent.ShouldBeFalse();
        PaymentAttempts.HasOpen(await LoadAsync(invoice.Id)).ShouldBeFalse();
        _isUnreadable = false;
        (await _payments.ProcessPaymentAsync(request)).Success.ShouldBeTrue();
        await ShouldBePaidOnceAsync(invoice.Id);
    }

    [Fact]
    public async Task SavedCard_NothingStaysOpen_AndTheNextClickPays()
    {
        var savedCards = new SavedCardTestDriver(_fixture, _shopper, _shopper.Gateway.Object);
        var card = await savedCards.StartAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        var service = ActivatorUtilities.CreateInstance<SavedPaymentMethodService>(
            _fixture.GetService<IServiceProvider>(), _settings.Object, _payments);
        var charge = new ChargeSavedMethodParameters
        {
            InvoiceId = invoice.Id,
            SavedPaymentMethodId = card.Id,
            IdempotencyKey = "pay_saved",
            RecordPaymentInsideLock = true
        };

        var first = await service.ChargeAsync(charge);

        first.ResultObject.ShouldNotBeNull().WasNotSent.ShouldBeTrue();
        await ShouldHaveNothingOpenAsync(invoice.Id);
        _isUnreadable = false;
        var second = await service.ChargeAsync(charge);
        second.Success.ShouldBeTrue(second.Messages.FirstOrDefault()?.Message);
        await ShouldBePaidOnceAsync(invoice.Id);
    }

    [Fact]
    public async Task ExpressWallet_NothingStaysOpen_AndTheNextClickPays()
    {
        await _shopper.StartCheckoutAsync();
        var express = CreateExpress();
        var address = new ExpressCheckoutAddressDto
        {
            AddressOne = "1 High Street",
            TownCity = "London",
            PostalCode = CheckoutPaymentTestDriver.Postcode,
            CountryCode = "GB"
        };
        var request = new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            PaymentToken = "tok_applepay",
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = CheckoutPaymentTestDriver.Email,
                FullName = "Test Shopper",
                ShippingAddress = address,
                BillingAddress = address
            }
        };

        var first = (await express.ProcessExpressCheckoutAsync(request)).Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();

        first.Success.ShouldBeFalse();
        var invoiceId = first.InvoiceId.ShouldNotBeNull(first.ErrorMessage);
        await ShouldHaveNothingOpenAsync(invoiceId);
        _isUnreadable = false;
        var second = (await express.ProcessExpressCheckoutAsync(request)).Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        second.Success.ShouldBeTrue(second.ErrorMessage);
        await ShouldBePaidOnceAsync(second.InvoiceId!.Value);
    }

    private CheckoutExpressPaymentService CreateExpress()
    {
        var members = Mock.Of<IMemberManager>();
        var guard = new CheckoutPaymentGuardService(
            _payments,
            _fixture.GetService<ICheckoutService>(),
            _shopper.Sessions,
            _fixture.GetService<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            members,
            _fixture.MockHttpContext,
            NullLogger<CheckoutPaymentGuardService>.Instance);
        return ActivatorUtilities.CreateInstance<CheckoutExpressPaymentService>(
            _fixture.GetService<IServiceProvider>(), _payments, guard, members, _fixture.MockHttpContext);
    }

    private async Task<Invoice> OpenInvoiceAsync()
    {
        await _shopper.StartCheckoutAsync();
        return await _shopper.OpenPaymentFormForInvoiceAsync();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _shopper.LoadAsync(invoiceId);
    }

    private async Task ShouldHaveNothingOpenAsync(Guid invoiceId)
    {
        _shopper.Gateway.Verify(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _shopper.Gateway.Verify(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _shopper.Gateway.Verify(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        var invoice = await LoadAsync(invoiceId);
        PaymentAttempts.HasOpen(invoice).ShouldBeFalse();
        InFlightPayment.IsMarked(invoice).ShouldBeFalse();
    }

    private async Task ShouldBePaidOnceAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.SingleAsync(p => p.InvoiceId == invoiceId)).Amount.ShouldBe(100m);
    }
}
