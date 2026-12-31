using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.ShippingTaxOverride;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Notifications.TaxGroup;
using Merchello.Core.Notifications.Warehouse;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.Notifications;

[Collection("Integration Tests")]
public class NotificationAuditIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public NotificationAuditIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
    }

    [Fact]
    public async Task UcpCartLifecycle_PublishesAllFiveProtocolCartNotifications_AndHonorsCancellation()
    {
        var published = new List<INotification>();
        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();

        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ProtocolCartCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolCartCreatingNotification, CancellationToken>((n, _) => published.Add(n))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ProtocolCartUpdatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolCartUpdatingNotification, CancellationToken>((n, _) => published.Add(n))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<ProtocolCartCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolCartCreatedNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<ProtocolCartUpdatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolCartUpdatedNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<ProtocolCartCanceledNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolCartCanceledNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemQuantityChangingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<BasketItemQuantityChangedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var adapter = ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(_fixture.ServiceProvider, mockPublisher.Object);
        var product = await CreateTestProductAsync();
        var agent = CreateTestAgentIdentity();

        // 1. Create cart -> Creating + Created
        var createRes = await adapter.CreateCartAsync(new UcpCreateCartRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2500 },
                    Quantity = 1
                }
            ]
        }, agent);

        createRes.Success.ShouldBeTrue();
        var cartId = ExtractId(createRes.Data);
        published.OfType<ProtocolCartCreatingNotification>().Count().ShouldBe(1);
        published.OfType<ProtocolCartCreatedNotification>().Count().ShouldBe(1);

        // 2. Update cart -> Updating + Updated
        var updateRes = await adapter.UpdateCartAsync(cartId, new UcpUpdateCartRequestDto
        {
            Currency = "USD",
            LineItems =
            [
                new UcpLineItemRequestDto
                {
                    Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2500 },
                    Quantity = 2
                }
            ]
        }, agent);

        updateRes.Success.ShouldBeTrue();
        published.OfType<ProtocolCartUpdatingNotification>().Count().ShouldBe(1);
        published.OfType<ProtocolCartUpdatedNotification>().Count().ShouldBe(1);

        // 3. Cancel update via ProtocolCartUpdatingNotification -> BadRequest with CancelReason
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ProtocolCartUpdatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolCartUpdatingNotification, CancellationToken>((n, _) => n.CancelOperation("Cart locked for update"))
            .ReturnsAsync(true);

        var blockedUpdate = await adapter.UpdateCartAsync(cartId, new UcpUpdateCartRequestDto { Currency = "USD" }, agent);
        blockedUpdate.Success.ShouldBeFalse();
        blockedUpdate.StatusCode.ShouldBe(400);
        blockedUpdate.Error.ShouldNotBeNull().Message.ShouldBe("Cart locked for update");

        // 4. Cancel cart -> Canceled
        var cancelRes = await adapter.CancelCartAsync(cartId, agent);
        cancelRes.Success.ShouldBeTrue();
        published.OfType<ProtocolCartCanceledNotification>().Count().ShouldBe(1);
        published.OfType<ProtocolCartCanceledNotification>().Single().CartId.ShouldBe(cartId);

        // 5. Cancel create via ProtocolCartCreatingNotification -> BadRequest with CancelReason
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ProtocolCartCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ProtocolCartCreatingNotification, CancellationToken>((n, _) => n.CancelOperation("Agent quota exceeded"))
            .ReturnsAsync(true);

        var blockedCreate = await adapter.CreateCartAsync(new UcpCreateCartRequestDto { Currency = "USD" }, agent);
        blockedCreate.Success.ShouldBeFalse();
        blockedCreate.StatusCode.ShouldBe(400);
        blockedCreate.Error.ShouldNotBeNull().Message.ShouldBe("Agent quota exceeded");
    }

    [Fact]
    public async Task TaxService_PropagatesCancelReason_ForTaxGroupAndShippingTaxOverrideNotifications()
    {
        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<TaxGroupCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<TaxGroupCreatingNotification, CancellationToken>((n, _) => n.CancelOperation("Custom tax group create block"))
            .ReturnsAsync(true);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<TaxGroupSavingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<TaxGroupSavingNotification, CancellationToken>((n, _) => n.CancelOperation("Custom tax group save block"))
            .ReturnsAsync(true);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<TaxGroupDeletingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<TaxGroupDeletingNotification, CancellationToken>((n, _) => n.CancelOperation("Custom tax group delete block"))
            .ReturnsAsync(true);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ShippingTaxOverrideCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ShippingTaxOverrideCreatingNotification, CancellationToken>((n, _) => n.CancelOperation("Custom override create block"))
            .ReturnsAsync(true);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ShippingTaxOverrideSavingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ShippingTaxOverrideSavingNotification, CancellationToken>((n, _) => n.CancelOperation("Custom override save block"))
            .ReturnsAsync(true);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<ShippingTaxOverrideDeletingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<ShippingTaxOverrideDeletingNotification, CancellationToken>((n, _) => n.CancelOperation("Custom override delete block"))
            .ReturnsAsync(true);

        var taxService = ActivatorUtilities.CreateInstance<TaxService>(_fixture.ServiceProvider, mockPublisher.Object);

        var builder = _fixture.CreateDataBuilder();
        var existingGroup = builder.CreateTaxGroup("Standard", 20m);
        var unusedGroup = builder.CreateTaxGroup("Unused", 5m);
        var existingOverride = new ShippingTaxOverride
        {
            Id = Guid.NewGuid(),
            CountryCode = "GB",
            ShippingTaxGroupId = existingGroup.Id
        };
        _fixture.DbContext.ShippingTaxOverrides.Add(existingOverride);
        await builder.SaveChangesAsync();

        var tgCreate = await taxService.CreateTaxGroup("Blocked", 10m);
        tgCreate.Success.ShouldBeFalse();
        tgCreate.Messages.Select(m => m.Message).ShouldContain("Custom tax group create block");

        var tgSave = await taxService.UpdateTaxGroup(existingGroup.Id, "Renamed", 15m);
        tgSave.Success.ShouldBeFalse();
        tgSave.Messages.Select(m => m.Message).ShouldContain("Custom tax group save block");

        var tgDelete = await taxService.DeleteTaxGroup(unusedGroup.Id);
        tgDelete.Success.ShouldBeFalse();
        tgDelete.Messages.Select(m => m.Message).ShouldContain("Custom tax group delete block");

        var ovCreate = await taxService.CreateShippingTaxOverrideAsync(new CreateShippingTaxOverrideDto
        {
            CountryCode = "US",
            ShippingTaxGroupId = existingGroup.Id
        });
        ovCreate.Success.ShouldBeFalse();
        ovCreate.Messages.Select(m => m.Message).ShouldContain("Custom override create block");

        var ovSave = await taxService.UpdateShippingTaxOverrideAsync(existingOverride.Id, new UpdateShippingTaxOverrideDto
        {
            ShippingTaxGroupId = existingGroup.Id
        });
        ovSave.Success.ShouldBeFalse();
        ovSave.Messages.Select(m => m.Message).ShouldContain("Custom override save block");

        var ovDelete = await taxService.DeleteShippingTaxOverrideAsync(existingOverride.Id);
        ovDelete.Success.ShouldBeFalse();
        ovDelete.Messages.Select(m => m.Message).ShouldContain("Custom override delete block");

        using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.TaxGroups.CountAsync(tg => tg.Id == existingGroup.Id || tg.Id == unusedGroup.Id)).ShouldBe(2);
        (await verifyDb.ShippingTaxOverrides.AnyAsync(o => o.Id == existingOverride.Id)).ShouldBeTrue();
    }

    [Fact]
    public async Task WarehouseService_CreateWarehouse_PropagatesCancelReason()
    {
        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<WarehouseCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<WarehouseCreatingNotification, CancellationToken>((n, _) => n.CancelOperation("Warehouse limit reached"))
            .ReturnsAsync(true);

        var warehouseService = ActivatorUtilities.CreateInstance<WarehouseService>(_fixture.ServiceProvider, mockPublisher.Object);

        var result = await warehouseService.CreateWarehouse(new CreateWarehouseParameters
        {
            Name = "Blocked Warehouse",
            Code = "BLK-01"
        });

        result.Success.ShouldBeFalse();
        result.Messages.Select(m => m.Message).ShouldContain("Warehouse limit reached");
    }

    [Fact]
    public async Task CheckoutService_PropagatesCancelReason_ForBasketItemAddingAndQuantityChanging()
    {
        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemAddingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<BasketItemAddingNotification, CancellationToken>((n, _) => n.CancelOperation("Restricted item cannot be added"))
            .ReturnsAsync(true);

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.ServiceProvider, mockPublisher.Object);
        var product = await CreateTestProductAsync();

        // 1. AddToBasketAsync (in-memory) preserves CancelReason
        var basket = checkoutService.CreateBasket("USD");
        var lineItem = checkoutService.CreateLineItem(product, 1)!;
        await checkoutService.AddToBasketAsync(basket, lineItem, "US");
        basket.Errors.Select(e => e.Message).ShouldContain("Restricted item cannot be added");

        // 2. UpdateLineItemQuantity records CancelReason when BasketItemQuantityChangingNotification cancels
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemAddingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<BasketItemAddedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemQuantityChangingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<BasketItemQuantityChangingNotification, CancellationToken>((n, _) => n.CancelOperation("Max quantity is 1 per customer"))
            .ReturnsAsync(true);

        var persistedBasket = checkoutService.CreateBasket("USD");
        var addedLine = checkoutService.CreateLineItem(product, 1)!;
        await checkoutService.AddToBasketAsync(persistedBasket, addedLine, "US");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = persistedBasket });
        _fixture.GetService<ICheckoutSessionService>().CacheBasket(persistedBasket);

        await checkoutService.UpdateLineItemQuantity(addedLine.Id, 5, "US");

        // Verify cached basket on HttpContext contains the CancelReason error and quantity stayed 1
        var cachedBasket = _fixture.MockHttpContext.HttpContext!.Items.Values.OfType<Basket>().FirstOrDefault(b => b.Id == persistedBasket.Id);
        cachedBasket.ShouldNotBeNull();
        cachedBasket!.Errors.Select(e => e.Message).ShouldContain("Max quantity is 1 per customer");
        cachedBasket.LineItems.Single(li => li.Id == addedLine.Id).Quantity.ShouldBe(1);
    }

    [Fact]
    public async Task SubscriptionService_CreateSubscription_PreservesHandlerMutationsAndHonorsBooleanCancelReturn()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "sub-audit@example.com");
        var product = await CreateTestProductAsync();
        await builder.SaveChangesAsync();

        // 1. Handler mutates PlanName, Amount, and ExtendedData on SubscriptionCreatingNotification
        var mutatingPublisher = new Mock<IMerchelloNotificationPublisher>();
        mutatingPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<SubscriptionCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionCreatingNotification, CancellationToken>((n, _) =>
            {
                n.Subscription.PlanName = "VIP Mutated Plan";
                n.Subscription.Amount = 19.99m;
                n.Subscription.ExtendedData["handlerTag"] = "vip-applied";
            })
            .ReturnsAsync(false);
        mutatingPublisher
            .Setup(p => p.PublishAsync(It.IsAny<SubscriptionCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var subService = ActivatorUtilities.CreateInstance<SubscriptionService>(_fixture.ServiceProvider, mutatingPublisher.Object);
        var created = await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Original Plan",
            PaymentProviderAlias = "manual",
            CurrencyCode = "USD",
            UnitAmount = 29.99m,
            Quantity = 1,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1
        });

        created.Success.ShouldBeTrue();
        created.ResultObject.ShouldNotBeNull();
        created.ResultObject!.PlanName.ShouldBe("VIP Mutated Plan");
        created.ResultObject.Amount.ShouldBe(19.99m);
        created.ResultObject.ExtendedData["handlerTag"].ShouldNotBeNull().ToString().ShouldBe("vip-applied");

        // 2. Publisher returning true without setting notification.Cancel still blocks creation
        var booleanCancelPublisher = new Mock<IMerchelloNotificationPublisher>();
        booleanCancelPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<SubscriptionCreatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var blockedService = ActivatorUtilities.CreateInstance<SubscriptionService>(_fixture.ServiceProvider, booleanCancelPublisher.Object);
        var blocked = await blockedService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Should Block",
            PaymentProviderAlias = "manual",
            CurrencyCode = "USD",
            UnitAmount = 29.99m,
            Quantity = 1
        });

        blocked.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task SubscriptionService_CreateSubscription_RecomputesAmountInStoreCurrency_RespectsTrialRemovalAndExtendedDataOptOut()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "sub-mutations@example.com");
        var product = await CreateTestProductAsync();
        await builder.SaveChangesAsync();

        CreateProviderSubscriptionRequest? capturedProviderRequest = null;
        var mockProvider = new Mock<IPaymentProvider>();
        var mockSubProvider = mockProvider.As<ISubscriptionPaymentProvider>();
        mockSubProvider
            .Setup(p => p.CreateSubscriptionAsync(It.IsAny<CreateProviderSubscriptionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<CreateProviderSubscriptionRequest, CancellationToken>((req, _) => capturedProviderRequest = req)
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded("sub_provider_123", SubscriptionStatus.Active));

        var mockProviderManager = new Mock<IPaymentProviderManager>();
        mockProviderManager
            .Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(mockProvider.Object, null));

        var mockExchangeRateCache = new Mock<IExchangeRateCache>();
        mockExchangeRateCache
            .Setup(c => c.GetRateAsync("EUR", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1.20m);

        var mutatingPublisher = new Mock<IMerchelloNotificationPublisher>();
        mutatingPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<SubscriptionCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionCreatingNotification, CancellationToken>((n, _) =>
            {
                // 1. Change Amount and CurrencyCode without manually touching AmountInStoreCurrency
                n.Subscription.Amount = 50.00m;
                n.Subscription.CurrencyCode = "EUR";
                // 2. Remove trial completely
                n.Subscription.HasTrial = false;
                n.Subscription.TrialEndsAt = null;
                // 3. Opt out of SubscriptionTaxIncludedInRenewal in ExtendedData
                n.Subscription.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal);
            })
            .ReturnsAsync(false);
        mutatingPublisher
            .Setup(p => p.PublishAsync(It.IsAny<SubscriptionCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var subService = ActivatorUtilities.CreateInstance<SubscriptionService>(
            _fixture.ServiceProvider,
            mutatingPublisher.Object,
            mockProviderManager.Object,
            mockExchangeRateCache.Object);

        var created = await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Pro Plan",
            PaymentProviderAlias = "stripe",
            CurrencyCode = "USD",
            UnitAmount = 29.99m,
            Quantity = 1,
            TrialDays = 14,
            TaxIncludedInRenewalAmount = true
        });

        created.Success.ShouldBeTrue();
        created.ResultObject.ShouldNotBeNull();
        var sub = created.ResultObject!;

        // 1. AmountInStoreCurrency recomputed via FX rate (50 EUR * 1.20 = 60 USD)
        sub.Amount.ShouldBe(50.00m);
        sub.CurrencyCode.ShouldBe("EUR");
        sub.AmountInStoreCurrency.ShouldBe(60.00m);

        // 2. Trial removal propagated to provider request and persisted subscription (no initialTrialEndsAt resurrection)
        capturedProviderRequest.ShouldNotBeNull();
        capturedProviderRequest!.TrialDays.ShouldBeNull();
        capturedProviderRequest.UnitAmount.ShouldBe(50.00m);
        capturedProviderRequest.CurrencyCode.ShouldBe("EUR");
        sub.HasTrial.ShouldBeFalse();
        sub.TrialEndsAt.ShouldBeNull();
        sub.Status.ShouldBe(SubscriptionStatus.Active);

        // 3. ExtendedData opt-out preserved (not overwritten back to true)
        sub.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.SubscriptionTaxIncludedInRenewal).ShouldBeFalse();

        // 4. Also verify same-currency amount mutation updates AmountInStoreCurrency directly
        var sameCurrencyPublisher = new Mock<IMerchelloNotificationPublisher>();
        sameCurrencyPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<SubscriptionCreatingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionCreatingNotification, CancellationToken>((n, _) =>
            {
                n.Subscription.Amount = 19.99m;
            })
            .ReturnsAsync(false);
        sameCurrencyPublisher
            .Setup(p => p.PublishAsync(It.IsAny<SubscriptionCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var sameCurrencyService = ActivatorUtilities.CreateInstance<SubscriptionService>(
            _fixture.ServiceProvider,
            sameCurrencyPublisher.Object);
        var sameCurrencyResult = await sameCurrencyService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Discounted USD Plan",
            PaymentProviderAlias = "manual",
            CurrencyCode = "USD",
            UnitAmount = 29.99m,
            Quantity = 1
        });

        sameCurrencyResult.Success.ShouldBeTrue();
        sameCurrencyResult.ResultObject!.Amount.ShouldBe(19.99m);
        sameCurrencyResult.ResultObject.AmountInStoreCurrency.ShouldBe(19.99m);
    }

    [Fact]
    public async Task CheckoutService_CancelRemoval_DoesNotPersistOrRotateConcurrencyStamp()
    {
        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemAddingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishAsync(It.IsAny<BasketItemAddedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<BasketItemRemovingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<BasketItemRemovingNotification, CancellationToken>((n, _) => n.CancelOperation("Required kit item cannot be removed"))
            .ReturnsAsync(true);

        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.ServiceProvider, mockPublisher.Object);
        var product = await CreateTestProductAsync();

        var basket = checkoutService.CreateBasket("USD");
        var lineItem = checkoutService.CreateLineItem(product, 2)!;
        await checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.GetService<ICheckoutSessionService>().CacheBasket(basket);

        string originalStamp;
        DateTime originalUpdated;
        using (var dbBefore = _fixture.CreateDbContext())
        {
            var persisted = await dbBefore.Baskets.AsNoTracking().SingleAsync(b => b.Id == basket.Id);
            originalStamp = persisted.ConcurrencyStamp;
            originalUpdated = persisted.DateUpdated;
        }

        // 1. UpdateLineItemQuantity(..., 0) cancelled -> no DB write, no stamp rotation, error cached on HttpContext
        await checkoutService.UpdateLineItemQuantity(lineItem.Id, 0, "US");

        using (var dbAfterZero = _fixture.CreateDbContext())
        {
            var persisted = await dbAfterZero.Baskets.AsNoTracking().SingleAsync(b => b.Id == basket.Id);
            persisted.ConcurrencyStamp.ShouldBe(originalStamp);
            persisted.DateUpdated.ShouldBe(originalUpdated);
            persisted.LineItems.ShouldContain(li => li.Id == lineItem.Id);
        }

        var cachedAfterZero = await checkoutService.GetBasket(new GetBasketParameters());
        cachedAfterZero.ShouldNotBeNull();
        cachedAfterZero!.Errors.Select(e => e.Message).ShouldContain("Required kit item cannot be removed");

        // 2. RemoveLineItem(...) cancelled -> no DB write, no stamp rotation, error cached on HttpContext
        await checkoutService.RemoveLineItem(lineItem.Id, "US");

        using (var dbAfterRemove = _fixture.CreateDbContext())
        {
            var persisted = await dbAfterRemove.Baskets.AsNoTracking().SingleAsync(b => b.Id == basket.Id);
            persisted.ConcurrencyStamp.ShouldBe(originalStamp);
            persisted.DateUpdated.ShouldBe(originalUpdated);
            persisted.LineItems.ShouldContain(li => li.Id == lineItem.Id);
        }

        var cachedAfterRemove = await checkoutService.GetBasket(new GetBasketParameters());
        cachedAfterRemove.ShouldNotBeNull();
        cachedAfterRemove!.Errors.Select(e => e.Message).ShouldContain("Required kit item cannot be removed");
    }

    [Fact]
    public async Task InvoiceService_CreateManualOrder_CancelsWhenOrderSavingNotificationCancelled()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        await builder.SaveChangesAsync();

        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<InvoiceSavingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<OrderCreatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<OrderSavingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<OrderSavingNotification, CancellationToken>((n, _) => n.CancelOperation("Manual order save blocked"))
            .ReturnsAsync(true);

        var invoiceService = ActivatorUtilities.CreateInstance<InvoiceService>(_fixture.ServiceProvider, mockPublisher.Object);

        var result = await invoiceService.CreateManualOrderAsync(
            new CreateManualOrderDto
            {
                BillingAddress = new AddressDto
                {
                    Name = "Test Buyer",
                    Email = "buyer@example.com",
                    AddressOne = "123 Main St",
                    TownCity = "London",
                    PostalCode = "SW1A 1AA",
                    CountryCode = "GB"
                },
                CustomItems =
                [
                    new AddCustomItemDto
                    {
                        Name = "Custom Widget",
                        Sku = "CW-1",
                        Price = 25m,
                        Quantity = 1,
                        IsPhysicalProduct = false
                    }
                ]
            },
            authorId: null,
            authorName: "Audit Test");

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage!.ShouldContain("Manual order save blocked");

        using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Invoices.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task InvoiceService_CreateOrderFromBasket_AbortsWhenOrderSavingNotificationCancelled()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var productType = builder.CreateProductType("General", "general");
        var root = builder.CreateProductRoot("Test Widget", taxGroup, productType);
        var product = builder.CreateProduct("Test Widget", root, 25m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50);
        await builder.SaveChangesAsync();

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var shippingService = _fixture.GetService<IShippingService>();
        var basket = checkoutService.CreateBasket("USD");
        basket.BillingAddress = new Core.Locality.Models.Address
        {
            Name = "Jane Buyer",
            Email = "jane@example.com",
            AddressOne = "100 Main St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US"
        };
        basket.ShippingAddress = basket.BillingAddress;
        var item = checkoutService.CreateLineItem(product, 1)!;
        await checkoutService.AddToBasketAsync(basket, item, "US");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var shippingSelection = await shippingService.GetShippingOptionsForBasket(
            new GetShippingOptionsParameters
            {
                Basket = basket,
                ShippingAddress = basket.ShippingAddress
            });
        var group = shippingSelection.WarehouseGroups.Single();
        var selectionKey = $"so:{shippingOption.Id}";

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = basket.ShippingAddress,
            ShippingSameAsBilling = true,
            SelectedShippingOptions = new Dictionary<Guid, string> { [group.GroupId] = selectionKey }
        };

        var mockPublisher = new Mock<IMerchelloNotificationPublisher>();
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<InvoiceSavingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<OrderCreatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockPublisher
            .Setup(p => p.PublishCancelableAsync(It.IsAny<OrderSavingNotification>(), It.IsAny<CancellationToken>()))
            .Callback<OrderSavingNotification, CancellationToken>((n, _) => n.CancelOperation("Order blocked by compliance rule"))
            .ReturnsAsync(true);

        var invoiceService = ActivatorUtilities.CreateInstance<InvoiceService>(_fixture.ServiceProvider, mockPublisher.Object);

        var result = await invoiceService.CreateOrderFromBasketAsync(basket, session);

        result.Success.ShouldBeFalse();
        result.Messages.Select(m => m.Message).ShouldContain(m => m != null && m.Contains("Order blocked by compliance rule"));

        using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Invoices.CountAsync()).ShouldBe(0);
    }

    private async Task<Product> CreateTestProductAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var productType = builder.CreateProductType("General", "general");
        var root = builder.CreateProductRoot("Test Widget", taxGroup, productType);
        var product = builder.CreateProduct("Test Widget", root, 25m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50);
        await builder.SaveChangesAsync();
        return product;
    }

    private static AgentIdentity CreateTestAgentIdentity() => new()
    {
        AgentId = "audit-agent-1",
        Protocol = ProtocolAliases.Ucp,
        ProfileUri = "https://agent.example.com/.well-known/ucp",
        Capabilities = [UcpCapabilityNames.Cart, UcpCapabilityNames.Checkout]
    };

    private static string ExtractId(object? data)
    {
        var json = JsonSerializer.Serialize(data);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("id").GetString()!;
    }
}
