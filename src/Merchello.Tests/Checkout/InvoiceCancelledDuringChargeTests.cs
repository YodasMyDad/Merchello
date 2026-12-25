using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The invoice is cancelled after the gateway took the money and before Merchello recorded it. Whichever way the
/// shopper paid, the payment must be recorded, and must never be given back or reported as failed.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceCancelledDuringChargeTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "stripe";
    private const string TransactionId = "txn_taken";
    private const string AbandonedReason = "Superseded by newer checkout invoice";

    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoices;
    private readonly IPaymentService _payments;
    private readonly Mock<IPaymentProvider> _gateway = new();

    public InvoiceCancelledDuringChargeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _invoices = fixture.GetService<IInvoiceService>();
        _payments = fixture.GetService<IPaymentService>();

        _gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = ProviderAlias,
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        _gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "cards",
                DisplayName = "Cards",
                MethodType = PaymentMethodTypes.Cards,
                IntegrationType = PaymentIntegrationType.DirectForm
            },
            new PaymentMethodDefinition
            {
                Alias = "applepay",
                DisplayName = "Apple Pay",
                IntegrationType = PaymentIntegrationType.Widget,
                IsExpressCheckout = true
            }
        ]);
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(_gateway.Object, new PaymentProviderSetting
            {
                ProviderAlias = ProviderAlias,
                DisplayName = "Stripe",
                IsEnabled = true,
                IsVaultingEnabled = true
            }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpressCheckout_KeepsThePaymentAndDoesNotGiveItBack(bool isCancelledByStaff)
    {
        var driver = new CheckoutPaymentTestDriver(_fixture);
        await driver.StartCheckoutAsync();
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                _gateway.Object,
                new PaymentProviderSetting { ProviderAlias = ProviderAlias, DisplayName = "Stripe", IsEnabled = true }));
        var invoiceId = Guid.Empty;
        _gateway
            .Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ExpressCheckoutRequest request, CancellationToken _) =>
            {
                await using (var db = _fixture.CreateDbContext())
                {
                    invoiceId = await db.Invoices.Where(i => i.BasketId == request.BasketId).Select(i => i.Id).SingleAsync();
                }

                await CancelAsync(invoiceId, isCancelledByStaff);
                return ExpressCheckoutResult.Completed(TransactionId, request.Amount);
            });
        var address = new ExpressCheckoutAddressDto
        {
            AddressOne = "1 High Street",
            TownCity = "London",
            PostalCode = CheckoutPaymentTestDriver.Postcode,
            CountryCode = "GB"
        };

        var result = await CreateExpressService().ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = ProviderAlias,
            MethodAlias = "applepay",
            PaymentToken = "tok_applepay",
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = CheckoutPaymentTestDriver.Email,
                FullName = "Test Shopper",
                ShippingAddress = address,
                BillingAddress = address
            }
        });

        var response = result.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        response.Success.ShouldBeTrue(response.ErrorMessage);
        await ShouldHoldThePaymentAsync(invoiceId, isCancelledByStaff);
        _gateway.Verify(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task SavedCardAtCheckout_KeepsThePayment(bool isCancelledByStaff, bool isRecordedByChargeService)
    {
        var (invoice, savedMethod, memberKey) = await SeedSavedCardInvoiceAsync();
        ChargeIsFollowedByCancellation(invoice.Id, isCancelledByStaff);
        var members = new Mock<IMemberManager>();
        members
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = "saved@example.com", UserName = "saved@example.com" });
        var checkout = new Mock<ICheckoutService>();
        checkout
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Basket { Id = Guid.NewGuid() });
        var service = new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _payments,
            CreateSavedMethodService(isRecordedByChargeService),
            _invoices,
            checkout.Object,
            _fixture.GetService<ICustomerService>(),
            members.Object,
            CreateGuard(members.Object),
            NullLogger<CheckoutSavedPaymentService>.Instance);

        var result = await service.ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            InvoiceId = invoice.Id,
            SavedPaymentMethodId = savedMethod.Id,
            IdempotencyKey = $"saved-{Guid.NewGuid():N}",
            AcceptedTerms = true
        });

        var response = result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        response.Success.ShouldBeTrue(response.ErrorMessage);
        await ShouldHoldThePaymentAsync(invoice.Id, isCancelledByStaff);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedCardChargedByAnotherService_KeepsThePayment(bool isCancelledByStaff)
    {
        var (invoice, savedMethod, _) = await SeedSavedCardInvoiceAsync();
        ChargeIsFollowedByCancellation(invoice.Id, isCancelledByStaff);
        CrudResult<Payment>? recorded = null;

        var result = await CreateSavedMethodService(isRecordingPayments: true).ChargeAsync(new ChargeSavedMethodParameters
        {
            InvoiceId = invoice.Id,
            SavedPaymentMethodId = savedMethod.Id,
            Amount = invoice.Total,
            RecordPaymentInsideLock = true,
            OnPaymentRecorded = r => recorded = r
        });

        result.Success.ShouldBeTrue(Messages(result.Messages));
        recorded.ShouldNotBeNull().Success.ShouldBeTrue(Messages(recorded.Messages));
        await ShouldHoldThePaymentAsync(invoice.Id, isCancelledByStaff);
    }

    [Fact]
    public async Task CaptureConfirmedAfterStaffCancelledTheInvoice_IsKeptAndNotedOnce()
    {
        var (invoice, _, _) = await SeedSavedCardInvoiceAsync();
        (await RecordAsync(PaymentCaptureStatus.Authorized)).Success.ShouldBeTrue();
        await CancelAsync(invoice.Id, isCancelledByStaff: true);

        (await RecordAsync(PaymentCaptureStatus.Captured)).Success.ShouldBeTrue();
        (await RecordAsync(PaymentCaptureStatus.Captured)).Success.ShouldBeTrue();

        var stored = await LoadAsync(invoice.Id);
        stored.IsCancelled.ShouldBeTrue();
        stored.Payments!.Single().CaptureStatus.ShouldBe(PaymentCaptureStatus.Captured);
        stored.Notes.Count(n => n.Description!.Contains(TransactionId) && n.Description.Contains("Refund")).ShouldBe(1);

        Task<CrudResult<Payment>> RecordAsync(PaymentCaptureStatus status) => _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            TransactionId = TransactionId,
            Amount = invoice.Total,
            CaptureStatus = status
        });
    }

    [Theory]
    [InlineData(Constants.PaymentProviders.Aliases.Manual, null)]
    [InlineData(ProviderAlias, Constants.PaymentProviders.Aliases.Manual)]
    public async Task PaymentTypedInByStaff_IsRefusedOnACancelledInvoice(string providerAlias, string? methodAlias)
    {
        var (invoice, _, _) = await SeedSavedCardInvoiceAsync();
        await CancelAsync(invoice.Id, isCancelledByStaff: true);

        var result = await _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = providerAlias,
            MethodAlias = methodAlias,
            TransactionId = "draft-1",
            Amount = invoice.Total
        });

        result.Success.ShouldBeFalse();
        (await LoadAsync(invoice.Id)).Payments.ShouldBeEmpty();
    }

    private void ChargeIsFollowedByCancellation(Guid invoiceId, bool isCancelledByStaff) => _gateway
        .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
        .Returns(async (ChargeVaultedMethodRequest request, CancellationToken _) =>
        {
            await CancelAsync(invoiceId, isCancelledByStaff);
            return PaymentResult.Completed(TransactionId, request.Amount);
        });

    private async Task CancelAsync(Guid invoiceId, bool isCancelledByStaff)
    {
        if (isCancelledByStaff)
        {
            (await _invoices.CancelInvoiceAsync(new CancelInvoiceParameters
            {
                InvoiceId = invoiceId,
                Reason = "Fraud check failed",
                AuthorName = "Staff"
            })).Success.ShouldBeTrue();
        }
        else
        {
            // Checkout keeps an invoice while it is being paid, until the wait for that payment is over
            (await ((ICheckoutInvoiceService)_invoices).CancelUnpaidInvoiceAsync(invoiceId, AbandonedReason)).ResultObject.ShouldBeFalse();
            await using (var db = _fixture.CreateDbContext())
            {
                var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
                invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc).ShouldBeTrue();
                await db.SaveChangesAsync();
            }

            _fixture.DbContext.ChangeTracker.Clear();
            var cancelled = await ((ICheckoutInvoiceService)_invoices).CancelUnpaidInvoiceAsync(invoiceId, AbandonedReason);
            cancelled.ResultObject.ShouldBeTrue(Messages(cancelled.Messages));
        }

        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ShouldHoldThePaymentAsync(Guid invoiceId, bool isCancelledByStaff)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var stored = await LoadAsync(invoiceId);
        var payment = stored.Payments!.Single();
        payment.TransactionId.ShouldBe(TransactionId);
        payment.PaymentSuccess.ShouldBeTrue();
        payment.Amount.ShouldBe(stored.Total);
        stored.IsCancelled.ShouldBe(isCancelledByStaff);
        stored.Orders!.ShouldAllBe(o => o.Status == (isCancelledByStaff ? OrderStatus.Cancelled : OrderStatus.OnHold));
        stored.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains(TransactionId));
    }

    private async Task<(Invoice Invoice, SavedPaymentMethod Method, Guid MemberKey)> SeedSavedCardInvoiceAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = builder.CreateCustomer("saved@example.com", "Saved", "Shopper");
        customer.MemberKey = memberKey;
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var shipping = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var invoice = builder.CreateInvoice(total: 50m, customer: customer);
        builder.CreateOrder(invoice, warehouse, shipping, OrderStatus.Pending);
        var savedMethod = builder.CreateSavedPaymentMethod(
            customer,
            providerAlias: ProviderAlias,
            expiryYear: DateTime.UtcNow.Year + 2);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (invoice, savedMethod, memberKey);
    }

    private SavedPaymentMethodService CreateSavedMethodService(bool isRecordingPayments) => new(
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        _fixture.PaymentProviderManagerMock.Object,
        _fixture.GetService<ICustomerService>(),
        _fixture.GetService<SavedPaymentMethodFactory>(),
        _fixture.GetService<IMerchelloNotificationPublisher>(),
        _fixture.GetService<IPaymentIdempotencyService>(),
        NullLogger<SavedPaymentMethodService>.Instance,
        isRecordingPayments ? _payments : null);

    private CheckoutExpressPaymentService CreateExpressService() => new(
        _fixture.PaymentProviderManagerMock.Object,
        _payments,
        _fixture.GetService<ISavedPaymentMethodService>(),
        _invoices,
        _fixture.GetService<ICheckoutService>(),
        _fixture.GetService<ICheckoutSessionService>(),
        _fixture.GetService<IBasketCalculationService>(),
        _fixture.GetService<ICustomerService>(),
        _fixture.GetService<IStorefrontContextService>(),
        _fixture.GetService<ICurrencyService>(),
        _fixture.GetService<IExchangeRateCache>(),
        Mock.Of<IMemberManager>(),
        _fixture.GetService<AddressFactory>(),
        _fixture.GetService<BasketFactory>(),
        _fixture.GetService<LineItemFactory>(),
        CreateGuard(Mock.Of<IMemberManager>()),
        Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
        _fixture.MockHttpContext,
        NullLogger<CheckoutExpressPaymentService>.Instance,
        lineItemService: _fixture.GetService<ILineItemService>());

    private CheckoutPaymentGuardService CreateGuard(IMemberManager members) => new(
        _payments,
        _fixture.GetService<ICheckoutService>(),
        _fixture.GetService<ICheckoutSessionService>(),
        _fixture.GetService<ICustomerService>(),
        Mock.Of<IPostPurchaseUpsellService>(),
        Mock.Of<IMediaService>(),
        new MediaUrlGeneratorCollection(() => []),
        members,
        _fixture.MockHttpContext,
        NullLogger<CheckoutPaymentGuardService>.Instance);

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders)
            .SingleAsync(i => i.Id == invoiceId);
    }

    private static string Messages(IEnumerable<ResultMessage> messages) => string.Join("; ", messages.Select(m => m.Message));
}
