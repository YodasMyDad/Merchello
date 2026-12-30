using System.Text;
using System.Text.Json.Nodes;
using Merchello.Controllers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Stripe;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Invoice = Merchello.Core.Accounting.Models.Invoice;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A shopper who pays with a wallet, against the real services and database. Each request gets a service of its own, as in
/// the shop.
/// </summary>
internal sealed class ExpressCheckoutTestDriver(ServiceTestFixture fixture)
{
    internal CheckoutPaymentTestDriver Shopper { get; } = new(fixture);

    /// <summary>Replaces the payment service, for what goes wrong after the charge.</summary>
    internal IPaymentService? PaymentsOverride { get; set; }

    /// <summary>Replaces the invoice service, for what goes wrong before the order is found.</summary>
    internal IInvoiceService? InvoicesOverride { get; set; }

    /// <summary>The settings that decide who may check out as a guest. Null for the default rule.</summary>
    internal IMerchelloStoreSettingsService? StoreSettingsOverride { get; set; }

    /// <summary>The signed-in member. Null for a guest.</summary>
    internal MemberIdentityUser? Member { get; set; }

    internal static Mock<IPaymentProvider> CreateGateway(string alias)
    {
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = alias, DisplayName = alias, SupportsRefunds = true });
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "applepay",
                DisplayName = "Apple Pay",
                IntegrationType = PaymentIntegrationType.Widget,
                IsExpressCheckout = true
            }
        ]);
        gateway.Setup(p => p.VoidPaymentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentVoidResult.Failure("Already settled."));
        gateway.Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RefundResult.Failure("The gateway is down."));
        return gateway;
    }

    internal void Use(IPaymentProvider provider)
    {
        var alias = provider.Metadata.Alias;
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                provider,
                new PaymentProviderSetting { ProviderAlias = alias, DisplayName = alias, IsEnabled = true }));
    }

    /// <summary>The currency of the page. Call <see cref="ForgetCurrency"/> at the end, because the tests of a class share the mock.</summary>
    /// <param name="code">The currency.</param>
    /// <param name="rate">What one of it is worth in the currency of the store.</param>
    /// <param name="decimals">Its decimals.</param>
    internal void UseCurrency(string code, decimal rate, int decimals)
    {
        fixture.SetExchangeRate(code, "USD", rate);
        SetCurrency(
            new StorefrontCurrencyContext(code, code, decimals, 1m / rate, "USD"),
            new StorefrontDisplayContext(code, code, decimals, 1m / rate, "USD", false, "GB", null));
    }

    internal void ForgetCurrency() => SetCurrency(null!, null!);

    private void SetCurrency(StorefrontCurrencyContext currency, StorefrontDisplayContext display)
    {
        var storefront = Mock.Get(fixture.GetService<IStorefrontContextService>());
        storefront.Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(currency);
        storefront.Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(display);
    }

    internal async Task<ExpressCheckoutResponseDto> PayAsync(
        string providerAlias,
        string token,
        decimal? approvedTotal = null,
        Dictionary<string, string>? providerData = null)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var result = await CreateService().ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = providerAlias,
            MethodAlias = "applepay",
            PaymentToken = token,
            CustomerData = CreateCustomer(),
            ProviderData = providerData,
            ApprovedTotal = approvedTotal,
            ApprovedCurrency = approvedTotal == null ? null : "USD"
        });
        fixture.DbContext.ChangeTracker.Clear();
        return result.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
    }

    /// <summary>What the page asks for when the shopper has approved the payment in a Stripe wallet.</summary>
    internal async Task<ExpressPaymentIntentResponseDto> CreateIntentAsync(
        decimal? shownTotal = null, bool hasCustomer = true, string currency = "USD")
    {
        fixture.DbContext.ChangeTracker.Clear();
        var result = await CreateService().CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "applepay",
            Amount = shownTotal,
            Currency = shownTotal == null ? null : currency,
            CountryCode = "GB",
            PostalCode = CheckoutPaymentTestDriver.Postcode,
            CustomerData = hasCustomer ? CreateCustomer() : null
        });
        fixture.DbContext.ChangeTracker.Clear();
        return result.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>();
    }

    internal async Task ApplyGiftCardAsync(GiftCard card) => await Shopper.Sessions.SaveAppliedGiftCardsAsync(
        Shopper.BasketId,
        [new AppliedGiftCardSessionItem { GiftCardId = card.Id, Code = card.Code, CurrencyCode = "USD", AppliedAmount = card.CurrentBalance, AvailableBalance = card.CurrentBalance }]);

    internal async Task<decimal> GetBalanceAsync(GiftCard card)
    {
        fixture.DbContext.ChangeTracker.Clear();
        return (await fixture.GetService<IGiftCardService>().GetGiftCardAsync(card.Id)).ShouldNotBeNull().CurrentBalance;
    }

    /// <summary>The newest order of the basket.</summary>
    internal async Task<Invoice> LoadOrderAsync()
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Where(i => i.BasketId == Shopper.BasketId && !i.IsCancelled)
            .OrderByDescending(i => i.DateCreated)
            .FirstAsync();
    }

    /// <summary>Stripe sends an event to the shop.</summary>
    /// <returns>Whether the shop accepted it. Otherwise Stripe sends it again.</returns>
    internal async Task<bool> DeliverAsync(JsonObject stripeEvent, IInvoiceService? invoices = null)
    {
        var payload = stripeEvent.ToJsonString();
        var security = new Mock<IWebhookSecurityService>();
        security
            .Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        context.Request.Headers["Stripe-Signature"] = EventUtility.GenerateSignatureHeader(payload, "whsec_fake");
        var controller = new PaymentWebhookController(
            fixture.PaymentProviderManagerMock.Object,
            Shopper.Payments,
            invoices ?? Shopper.Invoices,
            security.Object,
            NullLogger<PaymentWebhookController>.Instance,
            giftCardService: fixture.GetService<IGiftCardService>())
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        fixture.DbContext.ChangeTracker.Clear();
        var isAccepted = await controller.HandleWebhook("stripe", CancellationToken.None) is OkObjectResult or OkResult;
        fixture.DbContext.ChangeTracker.Clear();
        return isAccepted;
    }

    private static ExpressCheckoutCustomerDataDto CreateCustomer()
    {
        var address = new ExpressCheckoutAddressDto
        {
            AddressOne = "1 High Street",
            TownCity = "London",
            PostalCode = CheckoutPaymentTestDriver.Postcode,
            CountryCode = "GB"
        };
        return new ExpressCheckoutCustomerDataDto
        {
            Email = CheckoutPaymentTestDriver.Email,
            FullName = "Test Shopper",
            ShippingAddress = address,
            BillingAddress = address
        };
    }

    internal CheckoutExpressPaymentService CreateService()
    {
        var payments = PaymentsOverride ?? Shopper.Payments;
        var members = Mock.Of<IMemberManager>(m => m.IsLoggedIn() == (Member != null) && m.GetCurrentMemberAsync() == Task.FromResult(Member));
        var guard = new CheckoutPaymentGuardService(
            payments,
            fixture.GetService<ICheckoutService>(),
            Shopper.Sessions,
            fixture.GetService<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            members,
            fixture.MockHttpContext,
            NullLogger<CheckoutPaymentGuardService>.Instance,
            storeSettingsService: StoreSettingsOverride);
        return new CheckoutExpressPaymentService(
            fixture.PaymentProviderManagerMock.Object,
            payments,
            fixture.GetService<ISavedPaymentMethodService>(),
            InvoicesOverride ?? Shopper.Invoices,
            fixture.GetService<ICheckoutService>(),
            Shopper.Sessions,
            fixture.GetService<IBasketCalculationService>(),
            fixture.GetService<ICustomerService>(),
            fixture.GetService<IStorefrontContextService>(),
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<IExchangeRateCache>(),
            members,
            fixture.GetService<AddressFactory>(),
            fixture.GetService<BasketFactory>(),
            fixture.GetService<LineItemFactory>(),
            guard,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            fixture.MockHttpContext,
            NullLogger<CheckoutExpressPaymentService>.Instance,
            storeSettingsService: fixture.GetService<IMerchelloStoreSettingsService>(),
            lineItemService: fixture.GetService<ILineItemService>(),
            taxProviderManager: fixture.TaxProviderManagerMock.Object,
            giftCardService: fixture.GetService<IGiftCardService>(),
            taxService: fixture.GetService<ITaxService>(),
            taxOrchestrationService: fixture.GetService<ITaxOrchestrationService>());
    }
}
