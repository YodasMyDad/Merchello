using System.Net;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Integration tests for Phase 15 Persistent Guest Order Status (<c>/checkout/order-status/{token}</c>),
/// Guest Order Lookup (<c>/checkout/order-lookup</c>), lazy DB signing secret persistence,
/// GDPR erasure invalidation, non-oracle lookup parity, and <c>{{orderStatusUrl}}</c> email enrichment.
/// </summary>
[Collection("Integration Tests")]
public class Phase15OrderStatusLookupTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IOrderStatusLookupService _orderStatusLookupService;
    private readonly ICustomerPrivacyService _customerPrivacyService;

    public Phase15OrderStatusLookupTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _orderStatusLookupService = fixture.GetService<IOrderStatusLookupService>();
        _customerPrivacyService = fixture.GetService<ICustomerPrivacyService>();
    }

    [Theory]
    [InlineData("8d6f1c52-9a3b-4f1e-8f53-0c7f4f1f8a11", null, "/media/8d6f1c52-9a3b-4f1e-8f53-0c7f4f1f8a11.jpg")] // Chosen in the backoffice
    [InlineData("8d6f1c52-9a3b-4f1e-8f53-0c7f4f1f8a11", "1f0c7a52-0000-4f1e-8f53-0c7f4f1f8a22", "/media/1f0c7a52-0000-4f1e-8f53-0c7f4f1f8a22.jpg")]
    [InlineData("/media/mug.jpg", null, "/media/mug.jpg")]
    [InlineData("https://cdn.example.com/mug.jpg", null, "https://cdn.example.com/mug.jpg")]
    [InlineData("\\\\server\\mug.jpg", null, null)]
    public async Task OrderStatus_ShowsTheImageOfTheProduct(string rootImage, string? variantImage, string? expectedUrl)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("London Hub", "GB");
        var root = builder.CreateProductRoot("Ceramic Mug");
        root.RootImages = [rootImage];
        var product = builder.CreateProduct("Blue Mug", root, price: 25m);
        product.Images = variantImage == null ? [] : [variantImage];
        var invoice = builder.CreateInvoice("guest@example.com", total: 25m);
        invoice.InvoiceNumber = "INV-15099";
        builder.CreateLineItem(builder.CreateOrder(invoice, warehouse), product, quantity: 1, amount: 25m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var byLink = await _orderStatusLookupService.GetOrderStatusByTokenAsync(
            await _orderStatusLookupService.GenerateOrderStatusTokenAsync(invoice));
        var (byNumber, _, _) = await _orderStatusLookupService.LookupOrderAsync("INV-15099", "guest@example.com");

        byLink.ShouldNotBeNull().LineItems.ShouldHaveSingleItem().ImageUrl.ShouldBe(expectedUrl);
        byNumber.ShouldNotBeNull().LineItems.ShouldHaveSingleItem().ImageUrl.ShouldBe(expectedUrl);
    }

    [Fact]
    public async Task GenerateAndVerifyOrderStatusToken_LazilyPersistsStoreSecret_RejectsTampering_AndInvalidatesOnGdprErasure()
    {
        // Arrange: Ensure default store starts with NULL OrderStatusSigningSecret (legacy/upgraded DB state)
        var store = await _fixture.DbContext.MerchelloStores.FirstOrDefaultAsync();
        if (store == null)
        {
            store = new MerchelloStore
            {
                Id = Guid.NewGuid(),
                DisplayName = "Default Store",
                StoreKey = "default",
                IsDefault = true,
                OrderStatusSigningSecret = null
            };
            _fixture.DbContext.MerchelloStores.Add(store);
            await _fixture.DbContext.SaveChangesAsync();
        }
        else
        {
            store.OrderStatusSigningSecret = null;
            await _fixture.DbContext.SaveChangesAsync();
        }

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "guest@example.com", firstName: "Jane", lastName: "Guest");
        var warehouse = builder.CreateWarehouse("London Hub", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var taxGroup = builder.CreateTaxGroup("VAT", 20m);
        var productRoot = builder.CreateProductRoot("Ceramic Mug", taxGroup);
        var product = builder.CreateProduct("Blue Mug", productRoot, price: 25m);
        var invoice = builder.CreateInvoice(customerEmail: "guest@example.com", total: 35m, customer: customer);
        invoice.InvoiceNumber = "INV-15001";
        invoice.StoreId = null; // Legacy/default-store row (also validates upgrade compatibility)
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        builder.CreateLineItem(order, product, quantity: 1, amount: 25m, taxRate: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act: Use a service instance with no config secrets so lazy DB secret persistence on MerchelloStore is exercised
        var dbSecretLookupService = new OrderStatusLookupService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<OrderStatusLookupService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            _fixture.GetService<IStoreContext>());

        var token = await dbSecretLookupService.GenerateOrderStatusTokenAsync(invoice);
        token.ShouldStartWith($"v1.{invoice.Id:N}.");

        // Verify lazy DB persistence of signing secret on MerchelloStore (survives restarts)
        _fixture.DbContext.ChangeTracker.Clear();
        var persistedStore = await _fixture.DbContext.MerchelloStores.SingleAsync(s => s.Id == store.Id);
        persistedStore.OrderStatusSigningSecret.ShouldNotBeNullOrWhiteSpace();
        persistedStore.OrderStatusSigningSecret!.Length.ShouldBeGreaterThanOrEqualTo(32);

        // Token resolves full order status view with masked guest PII (never full street/phone/raw email)
        var view = await dbSecretLookupService.GetOrderStatusByTokenAsync(token);
        view.ShouldNotBeNull();
        view!.InvoiceId.ShouldBe(invoice.Id);
        view.InvoiceNumber.ShouldBe("INV-15001");
        view.CustomerEmail.ShouldBe("g***@example.com");
        view.BillingAddress.ShouldNotBeNull();
        view.BillingAddress!.AddressOne.ShouldBeNull();
        view.BillingAddress.Phone.ShouldBeNull();
        view.BillingAddress.Email.ShouldBeNull();
        view.LineItems.Count.ShouldBe(1);
        view.OrderStatusUrl.ShouldNotBeNull();
        view.OrderStatusUrl!.ShouldContain($"/checkout/order-status/{token}");

        // Tampered signature rejected
        var tamperedToken = token[..^4] + (token.EndsWith("AAAA") ? "BBBB" : "AAAA");
        (await dbSecretLookupService.GetOrderStatusByTokenAsync(tamperedToken)).ShouldBeNull();
        (await dbSecretLookupService.GetOrderStatusByTokenAsync("invalid-format")).ShouldBeNull();

        // GDPR Right to Erasure automatically invalidates the persistent order status token
        var eraseResult = await _customerPrivacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            Reason = "Customer requested GDPR erasure",
            ConfirmationEmail = "guest@example.com",
            AllowEraseWithOpenOrders = true
        });
        eraseResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        (await dbSecretLookupService.GetOrderStatusByTokenAsync(token)).ShouldBeNull();
        var (lookupAfterErase, _, _) = await dbSecretLookupService.LookupOrderAsync("INV-15001", "guest@example.com");
        lookupAfterErase.ShouldBeNull();
    }

    [Fact]
    public async Task LookupOrderAsync_MatchesHashPrefixCaseInsensitively_AndControllerHasZeroOracleAndRateLimits()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "buyer@example.com", firstName: "Alex", lastName: "Buyer");
        var warehouse = builder.CreateWarehouse("Main Warehouse", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 4m);
        var invoice = builder.CreateInvoice(customerEmail: "buyer@example.com", total: 44m, customer: customer);
        invoice.InvoiceNumber = "INV-15002";
        builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Service accepts leading '#' and case-insensitive order number + email
        var (found, token, url) = await _orderStatusLookupService.LookupOrderAsync("  #inv-15002 ", "  BUYER@example.com ");
        found.ShouldNotBeNull();
        found!.InvoiceId.ShouldBe(invoice.Id);
        token.ShouldNotBeNullOrWhiteSpace();
        url.ShouldNotBeNullOrWhiteSpace();

        // Wrong email vs unknown order return identical null results
        var wrongEmail = await _orderStatusLookupService.LookupOrderAsync("INV-15002", "other@example.com");
        var unknownOrder = await _orderStatusLookupService.LookupOrderAsync("INV-99999", "buyer@example.com");
        wrongEmail.Order.ShouldBeNull();
        unknownOrder.Order.ShouldBeNull();

        // Controller: zero existence oracle + PRG redirect + EnableCheckout=false 404 + rate limiting
        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        settingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings());

        var controller = new OrderStatusController(
            _orderStatusLookupService,
            settingsMock.Object,
            new AtomicRateLimiter(),
            NullLogger<OrderStatusController>.Instance,
            Options.Create(new MerchelloSettings { EnableCheckout = true }))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.70");

        var wrongEmailView = (await controller.LookupSubmit("INV-15002", "wrong@example.com"))
            .ShouldBeOfType<ViewResult>().Model.ShouldBeOfType<OrderLookupViewModel>();
        var unknownOrderView = (await controller.LookupSubmit("INV-99999", "buyer@example.com"))
            .ShouldBeOfType<ViewResult>().Model.ShouldBeOfType<OrderLookupViewModel>();

        wrongEmailView.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        wrongEmailView.ErrorMessage.ShouldBe(unknownOrderView.ErrorMessage);
        controller.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        controller.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        controller.Response.Headers["X-Robots-Tag"].ToString().ShouldContain("noindex");

        // Valid match -> PRG redirect to signed order-status URL
        var successResult = await controller.LookupSubmit("#INV-15002", "buyer@example.com");
        var redirect = successResult.ShouldBeOfType<RedirectResult>();
        redirect.Url.ShouldContain("/checkout/order-status/v1.");

        // Rate limiting triggers 429 after 5 attempts on the same order
        for (var i = 0; i < 4; i++)
        {
            await controller.LookupSubmit("INV-15002", "wrong@example.com");
        }

        var rateLimited = (await controller.LookupSubmit("INV-15002", "wrong@example.com"))
            .ShouldBeOfType<ViewResult>().Model.ShouldBeOfType<OrderLookupViewModel>();
        rateLimited.IsRateLimited.ShouldBeTrue();
        controller.Response.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);

        // EnableCheckout = false -> returns 404 NotFound
        var disabledController = new OrderStatusController(
            _orderStatusLookupService,
            settingsMock.Object,
            new AtomicRateLimiter(),
            NullLogger<OrderStatusController>.Instance,
            Options.Create(new MerchelloSettings { EnableCheckout = false }))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        (await disabledController.LookupForm()).ShouldBeOfType<NotFoundResult>();
        (await disabledController.Status(token!)).ShouldBeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task OrderStatusEmailEnrichmentHandler_AndEmailTokenResolver_PopulatePersistentOrderStatusUrl()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "emailtest@example.com");
        var warehouse = builder.CreateWarehouse("Email Hub", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var invoice = builder.CreateInvoice(customerEmail: "emailtest@example.com", total: 50m, customer: customer);
        invoice.InvoiceNumber = "INV-15003";
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        order.Invoice = invoice;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    Store = new StoreSettings { WebsiteUrl = "https://shop.example.com" }
                }
            });

        var handler = new OrderStatusEmailEnrichmentHandler(
            _orderStatusLookupService,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            storeSettingsMock.Object,
            _fixture.GetService<IStoreContext>(),
            NullLogger<OrderStatusEmailEnrichmentHandler>.Instance);

        var notification = new OrderCreatedNotification(order);
        await handler.HandleAsync(notification, CancellationToken.None);

        notification.State.TryGetValue(Constants.NotificationStateKeys.OrderStatusUrl, out var enrichedObj).ShouldBeTrue();
        var enrichedUrl = enrichedObj as string;
        enrichedUrl.ShouldNotBeNullOrWhiteSpace();
        enrichedUrl!.ShouldStartWith("https://shop.example.com/checkout/order-status/v1.");

        // Token resolver resolves {{orderStatusUrl}} and {{notification.orderStatusUrl}}
        var tokenResolver = _fixture.GetService<IEmailTokenResolver>();
        var emailModel = new EmailModel<OrderCreatedNotification>
        {
            Notification = notification,
            Store = new EmailStoreContext { WebsiteUrl = "https://shop.example.com" },
            Configuration = new EmailConfiguration()
        };

        tokenResolver.ResolveTokens("Track here: {{orderStatusUrl}}", emailModel)
            .ShouldBe($"Track here: {enrichedUrl}");
        tokenResolver.ResolveTokens("Alt: {{notification.orderStatusUrl}}", emailModel)
            .ShouldBe($"Alt: {enrichedUrl}");

        // Fallback when notification state has no OrderStatusUrl points to /checkout/order-lookup (never broken /account)
        var unenrichedNotification = new OrderCreatedNotification(order);
        var fallbackModel = new EmailModel<OrderCreatedNotification>
        {
            Notification = unenrichedNotification,
            Store = new EmailStoreContext { WebsiteUrl = "https://shop.example.com" },
            Configuration = new EmailConfiguration()
        };
        tokenResolver.ResolveTokens("{{orderStatusUrl}}", fallbackModel)
            .ShouldBe("https://shop.example.com/checkout/order-lookup");

        // Reminder, Overdue, and CustomStatus notifications are also enriched with {{orderStatusUrl}}
        var reminderNotification = new InvoiceReminderNotification(invoice, daysUntilDue: 3);
        await handler.HandleAsync(reminderNotification, CancellationToken.None);
        reminderNotification.State.TryGetValue(Constants.NotificationStateKeys.OrderStatusUrl, out var reminderUrl).ShouldBeTrue();
        (reminderUrl as string)!.ShouldStartWith("https://shop.example.com/checkout/order-status/v1.");

        var overdueNotification = new InvoiceOverdueNotification(invoice, daysOverdue: 7, reminderNumber: 1);
        await handler.HandleAsync(overdueNotification, CancellationToken.None);
        overdueNotification.State.TryGetValue(Constants.NotificationStateKeys.OrderStatusUrl, out var overdueUrl).ShouldBeTrue();
        (overdueUrl as string)!.ShouldStartWith("https://shop.example.com/checkout/order-status/v1.");

        var customStatusNotification = new OrderCustomStatusChangedNotification(order, null, new CustomOrderStatus { Alias = "engraving", Name = "Engraving" });
        await handler.HandleAsync(customStatusNotification, CancellationToken.None);
        customStatusNotification.State.TryGetValue(Constants.NotificationStateKeys.OrderStatusUrl, out var customUrl).ShouldBeTrue();
        (customUrl as string)!.ShouldStartWith("https://shop.example.com/checkout/order-status/v1.");
    }

    [Fact]
    public async Task GetOrderStatusByToken_WithNullSecretDoesNotWriteDb_ReturnsHttp404OnInvalidToken_AndBindsStoreId()
    {
        // Ensure default store starts with NULL OrderStatusSigningSecret
        var store = await _fixture.DbContext.MerchelloStores.FirstOrDefaultAsync();
        if (store == null)
        {
            store = new MerchelloStore
            {
                Id = Guid.NewGuid(),
                DisplayName = "Default Store",
                StoreKey = "default",
                IsDefault = true,
                OrderStatusSigningSecret = null
            };
            _fixture.DbContext.MerchelloStores.Add(store);
        }
        else
        {
            store.OrderStatusSigningSecret = null;
        }

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "sec@example.com");
        var warehouse = builder.CreateWarehouse("Sec Hub", "GB");
        var shipping = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var invoice = builder.CreateInvoice(customerEmail: "sec@example.com", total: 20m, customer: customer);
        invoice.InvoiceNumber = "INV-15099";
        invoice.StoreId = store.Id;
        builder.CreateOrder(invoice, warehouse, shipping, OrderStatus.Processing);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = _fixture.GetService<IStoreContext>();
        var dbSecretLookupService = new OrderStatusLookupService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<OrderStatusLookupService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            storeContext);

        string validToken;
        using (storeContext.BeginScope(store.Id, isDefaultStore: true))
        {
            // 1. GET with fake token while store secret is NULL MUST NOT create/persist a DB secret
            var invalidResult = await dbSecretLookupService.GetOrderStatusByTokenAsync($"v1.{invoice.Id:N}.AAAA");
            invalidResult.ShouldBeNull();

            _fixture.DbContext.ChangeTracker.Clear();
            (await _fixture.DbContext.MerchelloStores.SingleAsync(s => s.Id == store.Id)).OrderStatusSigningSecret.ShouldBeNull();

            // 2. OrderStatusController.Status returns HTTP 404 when order is not found / token invalid
            var settingsMock = new Mock<IMerchelloStoreSettingsService>();
            settingsMock
                .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MerchelloStoreRuntimeSettings());
            var controller = new OrderStatusController(
                dbSecretLookupService,
                settingsMock.Object,
                new AtomicRateLimiter(),
                NullLogger<OrderStatusController>.Instance,
                Options.Create(new MerchelloSettings { EnableCheckout = true }))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            var notFoundView = await controller.Status($"v1.{invoice.Id:N}.AAAA");
            notFoundView.ShouldBeOfType<ViewResult>();
            controller.Response.StatusCode.ShouldBe(StatusCodes.Status404NotFound);

            // 3. Token minted for Store A resolves cleanly under Store A
            validToken = await dbSecretLookupService.GenerateOrderStatusTokenAsync(invoice);
            (await dbSecretLookupService.GetOrderStatusByTokenAsync(validToken)).ShouldNotBeNull();
        }

        // Move invoice to Store B sharing the exact same signing secret -> StoreId binding still rejects token
        var otherStore = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            DisplayName = "Other Store",
            StoreKey = "other",
            IsDefault = false,
            OrderStatusSigningSecret = (await _fixture.DbContext.MerchelloStores.AsNoTracking().SingleAsync(s => s.Id == store.Id)).OrderStatusSigningSecret
        };
        _fixture.DbContext.MerchelloStores.Add(otherStore);
        var trackedInvoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == invoice.Id);
        trackedInvoice.StoreId = otherStore.Id;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using (storeContext.BeginScope(otherStore.Id, isDefaultStore: false))
        {
            (await dbSecretLookupService.GetOrderStatusByTokenAsync(validToken)).ShouldBeNull();
        }
    }
}
