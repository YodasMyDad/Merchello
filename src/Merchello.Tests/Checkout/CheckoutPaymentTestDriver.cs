using System.Collections.Concurrent;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Drives a shopper through checkout against the real services and database. Only the payment gateway is a stand-in.
/// </summary>
internal sealed class CheckoutPaymentTestDriver
{
    internal const string Email = "shopper@example.com";
    internal const string Postcode = "SW1A 1AA";

    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly CheckoutPaymentsOrchestrationService _orchestration;
    private int _sessionCount;

    internal CheckoutPaymentTestDriver(
        ServiceTestFixture fixture, IMerchelloStoreSettingsService? storeSettings = null, IMemberManager? members = null, Guid? existingBasketId = null)
    {
        members ??= Mock.Of<IMemberManager>();
        _fixture = fixture;
        if (existingBasketId is { } basketId)
        {
            BasketId = basketId;
        }
        else
        {
            _fixture.ResetDatabase();
            _fixture.ResetMocks();
            _fixture.MockHttpContext.ClearSession();
        }

        _fixture.MockHttpContext.HttpContext!.Request.QueryString = QueryString.Empty;
        _fixture.MockHttpContext.HttpContext.Request.Headers.Remove("Cookie");
        if (existingBasketId != null)
        {
            _fixture.MockHttpContext.HttpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={BasketId}";
        }

        _checkout = fixture.GetService<ICheckoutService>();
        Sessions = fixture.GetService<ICheckoutSessionService>();
        Invoices = fixture.GetService<IInvoiceService>();
        Payments = fixture.GetService<IPaymentService>();

        Gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        Gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "cards", DisplayName = "Card", IntegrationType = PaymentIntegrationType.HostedFields }
        ]);
        Gateway
            .Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => PaymentSessionResult.HostedFields("stripe", "cards", "/a.js", "/s.js", sessionId: $"pi_{++_sessionCount}"));
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                Gateway.Object,
                new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe", IsEnabled = true }));

        var guard = new CheckoutPaymentGuardService(
            Payments,
            _checkout,
            Sessions,
            fixture.GetService<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            members,
            fixture.MockHttpContext,
            NullLogger<CheckoutPaymentGuardService>.Instance,
            storeSettingsService: storeSettings);
        _orchestration = new CheckoutPaymentsOrchestrationService(
            fixture.PaymentProviderManagerMock.Object,
            Payments,
            Mock.Of<ISavedPaymentMethodService>(),
            Invoices,
            _checkout,
            Sessions,
            fixture.GetService<ICustomerService>(),
            fixture.GetService<IStorefrontContextService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            members,
            fixture.MockHttpContext,
            guard,
            Express.Object,
            Saved.Object,
            new RecordingWarningLogger<CheckoutPaymentsOrchestrationService>(Warnings),
            storeSettingsService: storeSettings,
            giftCardService: fixture.GetService<IGiftCardService>(),
            currencyService: fixture.GetService<ICurrencyService>());
    }

    internal Mock<IPaymentProvider> Gateway { get; } = new();

    /// <summary>The warnings and errors in the log.</summary>
    internal ConcurrentQueue<string> Warnings { get; } = new();

    internal Mock<ICheckoutExpressPaymentService> Express { get; } = new();

    internal Mock<ICheckoutSavedPaymentService> Saved { get; } = new();

    internal ICheckoutPaymentsOrchestrationService Orchestration => _orchestration;

    internal ICheckoutPaymentSessionCheckService Holds => _orchestration;

    internal ICheckoutSessionService Sessions { get; }

    internal IInvoiceService Invoices { get; }

    internal IPaymentService Payments { get; }

    internal Guid BasketId { get; private set; }

    internal async Task StartCheckoutAsync(string currency = "USD", decimal price = 100m, decimal taxRate = 0m)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Jacket", builder.CreateTaxGroup("Tax", taxRate));
        var product = builder.CreateProduct("Jacket", root, price);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
        await builder.SaveChangesAsync();
        await StartCheckoutAsync(product, currency);
    }

    internal async Task StartCheckoutAsync(Product product, string currency = "USD")
    {
        var basket = _checkout.CreateBasket(currency, currency);
        await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(product, 1), "GB");
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        BasketId = basket.Id;
        _fixture.MockHttpContext.HttpContext!.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={basket.Id}";
        await SaveAddressAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Saves the shopper's details and picks delivery again, as the checkout page does.
    /// </summary>
    internal async Task SaveAddressAsync(
        string postcode = Postcode, string email = Email, string street = "1 High Street", string? password = null, string name = "Test Shopper")
    {
        var basket = await GetBasketAsync();
        var address = new AddressDto
        {
            Name = name,
            AddressOne = street,
            TownCity = "London",
            PostalCode = postcode,
            Country = "United Kingdom",
            CountryCode = "GB",
            Email = email,
            Phone = "+442079460000"
        };
        var saved = await _checkout.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = email,
            BillingAddress = address,
            ShippingAddress = address,
            ShippingSameAsBilling = true,
            Password = password
        });
        saved.ResultObject.ShouldNotBeNull(saved.Messages.FirstOrDefault()?.Message);

        var initialized = await _checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = await GetBasketAsync(),
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = email
        });
        initialized.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Adds a shop that has the product and where the shopper can collect the order.
    /// </summary>
    internal async Task<Guid> AddPickupShopAsync(string name, string street)
    {
        var builder = _fixture.CreateDataBuilder();
        var shop = builder.CreateWarehouse(name, "GB");
        shop.AllowLocalPickup = true;
        (shop.Address.AddressOne, shop.Address.TownCity, shop.Address.PostalCode) = (street, "London", "WC2E 8JS");
        builder.AddServiceRegion(shop, "GB");
        var product = await _fixture.DbContext.Products.Include(p => p.ProductRoot).SingleAsync();
        builder.AddWarehouseToProductRoot(product.ProductRoot, shop);
        builder.CreateProductWarehouse(product, shop, stock: 5, trackStock: true);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return shop.Id;
    }

    /// <summary>Collects the order at a shop, or has it delivered again without one.</summary>
    internal async Task ChoosePickupAsync(Guid? shopId)
    {
        var result = await _checkout.SetFulfillmentModeAsync(new SetFulfillmentModeParameters
        {
            Basket = await GetBasketAsync(),
            Session = await Sessions.GetSessionAsync(BasketId),
            FulfillmentMode = shopId == null ? "ship" : "pickup",
            PickupWarehouseId = shopId
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    internal async Task ChangeQuantityAsync(int quantity)
    {
        var basket = await GetBasketAsync();
        await _checkout.UpdateLineItemQuantity(basket.LineItems.First(li => li.ProductId != null).Id, quantity, "GB");
        _fixture.DbContext.ChangeTracker.Clear();
        await SaveAddressAsync();
    }

    /// <summary>
    /// Saves the shopper's details the way the page does while they type, and before a wallet charges.
    /// </summary>
    internal async Task CaptureAddressAsync(string postcode = Postcode, string street = "1 High Street", string name = "Test Shopper")
    {
        var address = new AddressDto
        {
            Name = name,
            AddressOne = street,
            TownCity = "London",
            PostalCode = postcode,
            Country = "United Kingdom",
            CountryCode = "GB",
            Email = Email,
            Phone = "+442079460000"
        };
        (await _checkout.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = await GetBasketAsync(),
            Email = Email,
            BillingAddress = address,
            ShippingAddress = address,
            ShippingSameAsBilling = true,
            IsPartial = true
        })).ResultObject.ShouldNotBeNull();
    }

    internal async Task<GiftCard> IssueGiftCardAsync(decimal balance)
    {
        var result = await _fixture.GetService<IGiftCardService>().CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = balance,
            CurrencyCode = "USD"
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject.ShouldNotBeNull();
    }

    internal async Task<PaymentSessionResultDto> OpenPaymentFormAsync(
        string providerAlias = "stripe", string methodAlias = "cards", decimal? quoteTotalShown = null, decimal? orderTotalShown = null)
    {
        var result = await _orchestration.InitiatePaymentAsync(new InitiatePaymentDto
        {
            ProviderAlias = providerAlias,
            MethodAlias = methodAlias,
            ReturnUrl = "/checkout/return",
            CancelUrl = "/checkout/cancel",
            QuoteTotalShown = quoteTotalShown,
            OrderTotalShown = orderTotalShown
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result.Payload.ShouldBeOfType<PaymentSessionResultDto>();
    }

    internal async Task<Invoice> OpenPaymentFormForInvoiceAsync()
    {
        var session = await OpenPaymentFormAsync();
        session.Success.ShouldBeTrue(session.ErrorMessage);
        return await LoadAsync(session.InvoiceId!.Value);
    }

    internal async Task<CheckPaymentSessionResultDto> CheckAsync(
        PaymentSessionResultDto session, string methodAlias = "cards", string providerAlias = "stripe", decimal? orderTotalShown = null)
    {
        // A request of its own: it does not see what the last one changed in memory and did not save
        _fixture.DbContext.ChangeTracker.Clear();
        var items = _fixture.MockHttpContext.HttpContext!.Items;
        if (items["merchello:Basket"] is Basket basket)
        {
            items["merchello:Basket"] = await _checkout.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id });
        }

        return await _orchestration.CheckPaymentSessionAsync(new CheckPaymentSessionDto
        {
            InvoiceId = session.InvoiceId!.Value,
            SessionId = session.SessionId,
            ProviderAlias = providerAlias,
            MethodAlias = methodAlias,
            OrderTotalShown = orderTotalShown
        });
    }

    internal async Task<ProcessPaymentResultDto> SubmitConfirmedPaymentAsync(Guid invoiceId, string token, string methodAlias = "cards")
    {
        var result = await _orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            MethodAlias = methodAlias,
            PaymentMethodToken = token
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
    }

    internal async Task<PaymentReturnResultDto> ReturnAsync(Guid invoiceId, string token)
    {
        _fixture.MockHttpContext.HttpContext!.Request.QueryString =
            new QueryString($"?invoiceId={invoiceId}&provider=stripe&payment_intent={token}");
        var result = await _orchestration.HandleReturnAsync(new PaymentReturnQueryDto { InvoiceId = invoiceId, Provider = "stripe" });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    internal void GatewayAnswers(PaymentResult result) => Gateway
        .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(result);

    internal async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders)
            .SingleAsync(i => i.Id == invoiceId);
    }

    /// <summary>A webhook that completes the order removes the basket.</summary>
    internal async Task<bool> HasBasketAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Baskets.AnyAsync(b => b.Id == BasketId);
    }

    private async Task<Basket> GetBasketAsync() =>
        (await _checkout.GetBasket(new GetBasketParameters())).ShouldNotBeNull();

    /// <summary>
    /// The page shows the text of the key instead of the message, so the English text of both must be the same.
    /// </summary>
    public static void ShouldBeTranslatable(string? message, string? key)
    {
        using var stream = typeof(Merchello.Core.Constants).Assembly.GetManifestResourceStream(
            typeof(Merchello.Core.Constants).Assembly.GetManifestResourceNames().Single(n => n.EndsWith("checkout.en.json", StringComparison.Ordinal)));
        var texts = JsonSerializer.Deserialize<Dictionary<string, string>>(stream!)!;
        texts.ShouldContainKeyAndValue(key.ShouldNotBeNull(), message.ShouldNotBeNull());
    }
}
