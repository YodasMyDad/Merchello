using System.Globalization;
using Merchello.Core;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Adds a signed-in shopper with saved cards to <see cref="CheckoutPaymentTestDriver"/>.
/// </summary>
internal sealed class SavedCardTestDriver
{
    internal const string ProviderAlias = "stripe";

    private readonly ServiceTestFixture _fixture;
    private readonly CheckoutPaymentTestDriver _shopper;
    private readonly IGiftCardService? _giftCards;
    private CheckoutSavedPaymentService? _checkout;

    internal SavedCardTestDriver(ServiceTestFixture fixture, CheckoutPaymentTestDriver shopper, IPaymentProvider gateway, IGiftCardService? giftCards = null)
    {
        _giftCards = giftCards;
        _fixture = fixture;
        _shopper = shopper;
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                gateway,
                new PaymentProviderSetting { ProviderAlias = ProviderAlias, DisplayName = "Stripe", IsEnabled = true, IsVaultingEnabled = true }));
    }

    /// <summary>
    /// Fills in checkout.
    /// </summary>
    /// <returns>The shopper's first saved card.</returns>
    internal async Task<SavedPaymentMethod> StartAsync()
    {
        await _shopper.StartCheckoutAsync();
        var customer = await _fixture.DbContext.Customers.FirstOrDefaultAsync(c => c.Email == CheckoutPaymentTestDriver.Email)
            ?? _fixture.CreateDataBuilder().CreateCustomer(CheckoutPaymentTestDriver.Email, "Test", "Shopper");
        customer.MemberKey = Guid.NewGuid();
        await _fixture.DbContext.SaveChangesAsync();
        _checkout = CreateCheckout(customer.MemberKey.Value);
        return await AddCardAsync();
    }

    internal async Task<SavedPaymentMethod> AddCardAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = await _fixture.DbContext.Customers.FirstAsync(c => c.Email == CheckoutPaymentTestDriver.Email);
        var card = builder.CreateSavedPaymentMethod(customer, providerAlias: ProviderAlias, expiryYear: DateTime.UtcNow.Year + 2);
        card.ProviderCustomerId = "cus_1";
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return card;
    }

    internal async Task<ProcessPaymentResultDto> PayAsync(SavedPaymentMethod card, string key, Guid? invoiceId = null, decimal? quoteTotalShown = null, decimal? orderTotalShown = null)
    {
        var result = await _checkout.ShouldNotBeNull().ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            SavedPaymentMethodId = card.Id,
            InvoiceId = invoiceId,
            IdempotencyKey = key,
            AcceptedTerms = true,
            QuoteTotalShown = quoteTotalShown,
            OrderTotalShown = orderTotalShown
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
    }

    /// <summary>What the page sends once the shopper has passed 3D Secure in the browser.</summary>
    internal async Task<ProcessPaymentResultDto> ConfirmAsync(SavedPaymentMethod card, string key, Guid invoiceId, string paymentIntentId)
    {
        var result = await _checkout.ShouldNotBeNull().ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            SavedPaymentMethodId = card.Id,
            InvoiceId = invoiceId,
            IdempotencyKey = key,
            ConfirmedPaymentIntentId = paymentIntentId,
            AcceptedTerms = true
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
    }

    /// <summary>
    /// What "pay another way" does once the shopper has waited long enough.
    /// </summary>
    internal async Task EndTheWaitAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc).ShouldBeTrue();
        await db.SaveChangesAsync();
    }

    internal async Task LetTimePassAsync(Guid invoiceId, TimeSpan time)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] =
            (DateTime.UtcNow - time).ToString("O", CultureInfo.InvariantCulture);
        await db.SaveChangesAsync();
    }

    private CheckoutSavedPaymentService CreateCheckout(Guid memberKey)
    {
        var members = new Mock<IMemberManager>();
        members
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1)
            {
                Key = memberKey,
                Email = CheckoutPaymentTestDriver.Email,
                UserName = CheckoutPaymentTestDriver.Email
            });
        return new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _shopper.Payments,
            new SavedPaymentMethodService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.PaymentProviderManagerMock.Object,
                _fixture.GetService<ICustomerService>(),
                _fixture.GetService<SavedPaymentMethodFactory>(),
                _fixture.GetService<IMerchelloNotificationPublisher>(),
                _fixture.GetService<IPaymentIdempotencyService>(),
                NullLogger<SavedPaymentMethodService>.Instance,
                _shopper.Payments),
            _shopper.Invoices,
            _fixture.GetService<ICheckoutService>(),
            _fixture.GetService<ICustomerService>(),
            members.Object,
            new CheckoutPaymentGuardService(
                _shopper.Payments,
                _fixture.GetService<ICheckoutService>(),
                _shopper.Sessions,
                _fixture.GetService<ICustomerService>(),
                Mock.Of<IPostPurchaseUpsellService>(),
                Mock.Of<IMediaService>(),
                new MediaUrlGeneratorCollection(() => []),
                members.Object,
                _fixture.MockHttpContext,
                NullLogger<CheckoutPaymentGuardService>.Instance),
            new RecordingWarningLogger<CheckoutSavedPaymentService>(_shopper.Warnings),
            _shopper.Sessions,
            giftCardService: _giftCards);
    }
}
