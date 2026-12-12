using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// SF-1: the saved-payment "already settled" guard must only short-circuit for invoices that are really settled.
/// A split-tender gift-card row alone leaves a balance due and must flow into the normal charge path on the SAME invoice.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditSavedPaymentSettledGuardTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;

    public PostAuditSavedPaymentSettledGuardTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _checkoutService = _fixture.GetService<ICheckoutService>();
        _invoiceService = _fixture.GetService<IInvoiceService>();
        _paymentService = _fixture.GetService<IPaymentService>();
    }

    [Fact]
    public async Task SF1_ProcessSavedPaymentAsync_PartiallyPaidGiftCardInvoice_ChargesRemainingBalanceOnSameInvoiceInsteadOfConfirming()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer("split-tender-sf1@example.com", "Split", "Tender");
        customer.MemberKey = memberKey;

        var basket = dataBuilder.CreateBasket(customer.Id);
        basket.LineItems = [new LineItem { Name = "Widget", Sku = "WID-SF1", Quantity = 1, Amount = 50m, LineItemType = LineItemType.Product }];
        basket.BillingAddress = CreateUsAddress(customer.Email);
        basket.ShippingAddress = CreateUsAddress(customer.Email);

        // Invoice total 50 with ONLY a 20.00 split-tender gift-card redemption row (card charge abandoned / left in requiresAction)
        var partiallyPaidInvoice = dataBuilder.CreateInvoice(customer.Email, total: 50m, customer: customer);
        partiallyPaidInvoice.BasketId = basket.Id;
        var giftCardPayment = dataBuilder.CreatePayment(partiallyPaidInvoice, 20m, partiallyPaidInvoice.CurrencyCode, "Gift Card");
        giftCardPayment.PaymentProviderAlias = Constants.PaymentProviders.Aliases.GiftCard;
        giftCardPayment.TransactionId = $"gc:{Guid.NewGuid():N}:{Guid.NewGuid():N}";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Sanity: the invoice-service lookup used by the guard does return this partially-paid invoice
        var guardCandidate = await _invoiceService.GetPaidInvoiceForBasketAsync(basket.Id);
        guardCandidate.ShouldNotBeNull();
        guardCandidate!.Id.ShouldBe(partiallyPaidInvoice.Id);

        var savedMethod = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            MethodType = SavedPaymentMethodType.Card,
            ProviderMethodId = "pm_test_sf1",
            DisplayLabel = "Visa 4242",
            ExpiryMonth = 12,
            ExpiryYear = DateTime.UtcNow.Year + 2
        };

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = customer.Email, UserName = customer.Email });

        var events = new List<string>();
        ChargeSavedMethodParameters? capturedCharge = null;
        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock
            .Setup(s => s.GetPaymentMethodAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(savedMethod);
        savedMethodServiceMock
            .Setup(s => s.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()))
            .Callback<ChargeSavedMethodParameters, CancellationToken>((p, _) =>
            {
                capturedCharge = p;
                events.Add("charge");
            })
            .ReturnsAsync(new CrudResult<PaymentResult> { ResultObject = PaymentResult.Failed("Card declined.") });

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "cards",
                DisplayName = "Cards",
                MethodType = PaymentMethodTypes.Cards,
                IntegrationType = PaymentIntegrationType.DirectForm
            }
        ]);
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(pm => pm.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true, IsVaultingEnabled = true }));

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateUsAddress(customer.Email),
            ShippingAddress = CreateUsAddress(customer.Email),
            SelectedPaymentProviderAlias = "stripe",
            SelectedPaymentMethodAlias = "cards",
            SelectedShippingOptions = new Dictionary<Guid, string> { [Guid.NewGuid()] = $"so:{Guid.NewGuid()}" }
        };
        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock
            .Setup(s => s.GetSessionAsync(basket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(session);

        // Spy over the real invoice service: reads are forwarded to production code, writes are recorded.
        var invoiceServiceSpy = new Mock<IInvoiceService>();
        invoiceServiceSpy
            .Setup(i => i.GetPaidInvoiceForBasketAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => _invoiceService.GetPaidInvoiceForBasketAsync(id, ct));
        invoiceServiceSpy
            .Setup(i => i.GetUnpaidInvoiceForBasketAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => _invoiceService.GetUnpaidInvoiceForBasketAsync(id, ct));
        invoiceServiceSpy
            .Setup(i => i.GetInvoiceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => _invoiceService.GetInvoiceAsync(id, ct));
        invoiceServiceSpy
            .Setup(i => i.PublishDeferredInvoiceNotificationsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("publish"))
            .Returns(Task.CompletedTask);
        invoiceServiceSpy
            .Setup(i => i.CreateOrderFromBasketAsync(It.IsAny<Basket>(), It.IsAny<CheckoutSession>(), It.IsAny<InvoiceSource?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Callback(() => events.Add("create-invoice"))
            .ReturnsAsync(new CrudResult<Invoice>
            {
                Messages = [new ResultMessage { ResultMessageType = Core.Shared.Models.Enums.ResultMessageType.Error, Message = "A second invoice must never be minted." }]
            });

        var service = new CheckoutSavedPaymentService(
            providerManagerMock.Object,
            _paymentService,
            savedMethodServiceMock.Object,
            invoiceServiceSpy.Object,
            checkoutServiceMock.Object,
            _fixture.GetService<ICustomerService>(),
            memberManagerMock.Object,
            CreateGuardService(memberManagerMock.Object),
            Mock.Of<ILogger<CheckoutSavedPaymentService>>(),
            checkoutSessionService: sessionServiceMock.Object);

        var result = await service.ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            InvoiceId = null,
            SavedPaymentMethodId = savedMethod.Id,
            IdempotencyKey = "saved-sf1-retry",
            AcceptedTerms = true
        });

        // The guard must NOT hand out a success/confirmation for an invoice that still has 30.00 due
        var dto = result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        dto.Success.ShouldBeFalse("a partially-paid invoice must never be confirmed as settled");
        dto.RedirectUrl.ShouldBeNull();
        dto.InvoiceId.ShouldBe(partiallyPaidInvoice.Id);

        // The remaining balance is charged exactly once, on the SAME invoice
        savedMethodServiceMock.Verify(
            s => s.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()),
            Times.Once);
        capturedCharge.ShouldNotBeNull();
        capturedCharge!.InvoiceId.ShouldBe(partiallyPaidInvoice.Id);
        capturedCharge.Amount.ShouldBe(30m);

        // No deferred notifications before a real charge, no second invoice, session bound to the reused invoice
        events.ShouldBe(["charge"]);
        sessionServiceMock.Verify(
            s => s.SetInvoiceIdAsync(basket.Id, partiallyPaidInvoice.Id, It.IsAny<CancellationToken>()),
            Times.Once);

        var invoiceCountForBasket = await _fixture.DbContext.Invoices
            .AsNoTracking()
            .CountAsync(i => i.BasketId == basket.Id);
        invoiceCountForBasket.ShouldBe(1);
    }

    private CheckoutPaymentGuardService CreateGuardService(IMemberManager memberManager) =>
        new(
            _paymentService,
            _checkoutService,
            _fixture.GetService<ICheckoutSessionService>(),
            _fixture.GetService<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            memberManager,
            _fixture.GetService<IHttpContextAccessor>(),
            Mock.Of<ILogger<CheckoutPaymentGuardService>>(),
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>());

    private static Address CreateUsAddress(string email) => new()
    {
        Name = "Test Buyer",
        Email = email,
        AddressOne = "123 Market St",
        TownCity = "Austin",
        CountyState = new CountyState { Name = "Texas", RegionCode = "TX" },
        PostalCode = "78701",
        Country = "United States",
        CountryCode = "US"
    };
}
