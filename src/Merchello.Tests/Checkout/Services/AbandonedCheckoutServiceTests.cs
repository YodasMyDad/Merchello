using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout.Services;

public class AbandonedCheckoutServiceTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly IAbandonedCheckoutService _service;
    private readonly ICurrencyService _currencyService;
    private readonly BasketFactory _basketFactory = new();
    private readonly AddressFactory _addressFactory = new();

    public AbandonedCheckoutServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _service = _fixture.GetService<IAbandonedCheckoutService>();
        _currencyService = _fixture.GetService<ICurrencyService>();
    }

    public void Dispose() => GC.SuppressFinalize(this);

    #region TrackCheckoutActivityAsync

    [Fact]
    public async Task TrackCheckoutActivity_WithBasketAndEmail_CreatesRecord()
    {
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.TrackCheckoutActivityAsync(basket, "customer@test.com");

        var record = await _service.GetByBasketIdAsync(basket.Id);
        record.ShouldNotBeNull();
        record.Email.ShouldBe("customer@test.com");
        record.Status.ShouldBe(AbandonedCheckoutStatus.Active);
        record.BasketTotal.ShouldBe(basket.Total);
    }

    [Fact]
    public async Task TrackCheckoutActivity_WithoutEmail_DoesNotCreateRecord()
    {
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.TrackCheckoutActivityAsync(basket, null);

        var record = await _service.GetByBasketIdAsync(basket.Id);
        record.ShouldBeNull();
    }

    [Fact]
    public async Task TrackCheckoutActivity_ExistingRecord_UpdatesActivity()
    {
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();

        // Track initial activity
        await _service.TrackCheckoutActivityAsync(basket, "customer@test.com");

        // Wait briefly and track again
        await Task.Delay(50);
        basket.Total = 150m;
        await _service.TrackCheckoutActivityAsync(basket, "customer@test.com");

        var record = await _service.GetByBasketIdAsync(basket.Id);
        record.ShouldNotBeNull();
        record.BasketTotal.ShouldBe(150m);
    }

    [Fact]
    public async Task TrackCheckoutActivity_AbandonedRecord_TransitionsToRecoveredAndPreservesHistory()
    {
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        var originalAbandoned = DateTime.UtcNow.AddHours(-2);
        var abandoned = new AbandonedCheckout
        {
            BasketId = basket.Id,
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = originalAbandoned,
            BasketTotal = 100m,
            RecoveryEmailsSent = 2
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.TrackCheckoutActivityAsync(basket, "customer@test.com");

        var record = await _service.GetByBasketIdAsync(basket.Id);
        record.ShouldNotBeNull();
        record.Status.ShouldBe(AbandonedCheckoutStatus.Recovered);
        record.DateRecovered.ShouldNotBeNull();
        record.RecoveryEmailsSent.ShouldBe(2);
        record.DateAbandoned.ShouldBe(originalAbandoned);
    }

    [Fact]
    public async Task TrackCheckoutActivity_StoresLineItemsSnapshotInExtendedData()
    {
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.TrackCheckoutActivityAsync(basket, "snapshot@test.com", acceptsMarketing: true);

        var record = await _service.GetByBasketIdAsync(basket.Id);
        record.ShouldNotBeNull();
        record.AcceptsMarketing.ShouldBeTrue();
        var snapshots = AbandonedCheckoutService.DeserializeLineItemSnapshots(record.ExtendedData);
        snapshots.Count.ShouldBe(1);
        snapshots[0].Sku.ShouldBe("TEST-001");
        snapshots[0].Name.ShouldBe("Test Product");
        snapshots[0].Quantity.ShouldBe(1);
    }

    [Fact]
    public async Task TrackCheckoutActivity_UpdatesEmail_WhenDifferent()
    {
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.TrackCheckoutActivityAsync(basket, "old@test.com");
        await _service.TrackCheckoutActivityAsync(basket, "new@test.com");

        var record = await _service.GetByBasketIdAsync(basket.Id);
        record.ShouldNotBeNull();
        record.Email.ShouldBe("new@test.com");
    }

    [Fact]
    public async Task TrackCheckoutActivity_WithBasketId_RefreshesSnapshotFromBasket()
    {
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.TrackCheckoutActivityAsync(basket, "customer@test.com");

        _fixture.DbContext.ChangeTracker.Clear();
        var basketInDb = await _fixture.DbContext.Baskets.FindAsync(basket.Id);
        basketInDb.ShouldNotBeNull();
        basketInDb.Total = 225m;
        basketInDb.Currency = "USD";
        basketInDb.CurrencySymbol = "$";
        basketInDb.BillingAddress.Name = "Updated Name";
        basketInDb.BillingAddress.Email = "updated@example.com";
        var additionalItem = LineItemFactory.CreateCustomLineItem(
            Guid.Empty,
            "Another Product",
            "TEST-002",
            125m,
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m);
        additionalItem.LineItemType = LineItemType.Product;
        basketInDb.LineItems.Add(additionalItem);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.TrackCheckoutActivityAsync(basket.Id);

        var record = await _service.GetByBasketIdAsync(basket.Id);
        record.ShouldNotBeNull();
        record.BasketTotal.ShouldBe(225m);
        record.CurrencyCode.ShouldBe("USD");
        record.CurrencySymbol.ShouldBe("$");
        record.CustomerName.ShouldBe("Updated Name");
        record.ItemCount.ShouldBe(2);
    }

    #endregion

    #region DetectAbandonedCheckoutsAsync

    [Fact]
    public async Task DetectAbandoned_ActiveCheckoutPastThreshold_MarksAsAbandoned()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Active,
            LastActivityUtc = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 50m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
        record.DateAbandoned.ShouldNotBeNull();
        record.RecoveryToken.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task DetectAbandoned_ActiveCheckoutWithinThreshold_RemainsActive()
    {
        var active = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Active,
            LastActivityUtc = DateTime.UtcNow.AddMinutes(-30),
            BasketTotal = 50m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(active);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));

        var record = await _service.GetByIdAsync(active.Id);
        record.ShouldNotBeNull();
        record.Status.ShouldBe(AbandonedCheckoutStatus.Active);
    }

    [Fact]
    public async Task DetectAbandoned_AlreadyAbandoned_DoesNotReprocess()
    {
        var originalDate = DateTime.UtcNow.AddDays(-1);
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            LastActivityUtc = DateTime.UtcNow.AddHours(-5),
            DateAbandoned = originalDate,
            BasketTotal = 50m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.DetectAbandonedCheckoutsAsync(TimeSpan.FromHours(1));

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.DateAbandoned.ShouldBe(originalDate);
    }

    #endregion

    #region SendScheduledRecoveryEmailsAsync

    [Fact]
    public async Task SendScheduledRecoveryEmails_FirstEmailDue_IncrementsCounter()
    {
        SeedEnabledRecoveryEmailConfig(Constants.EmailTopics.CheckoutAbandonedFirst);
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 100m,
            RecoveryEmailsSent = 0
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.SendScheduledRecoveryEmailsAsync();

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.RecoveryEmailsSent.ShouldBe(1);
        record.LastRecoveryEmailSentUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task SendScheduledRecoveryEmails_WithoutEnabledConfigOrHandler_DoesNotIncrementCounter()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "unconfigured@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 100m,
            RecoveryEmailsSent = 0
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.SendScheduledRecoveryEmailsAsync();

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.RecoveryEmailsSent.ShouldBe(0);
        record.LastRecoveryEmailSentUtc.ShouldBeNull();
    }

    [Fact]
    public async Task SendScheduledRecoveryEmails_FirstEmailDue_PublishesConcreteNotificationType()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 100m,
            RecoveryEmailsSent = 0
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            publisherMock.Object,
            _fixture.GetService<IOptions<AbandonedCheckoutSettings>>(),
            _fixture.GetService<IOptions<Merchello.Core.Shared.Models.MerchelloSettings>>(),
            _fixture.GetService<ILogger<AbandonedCheckoutService>>());

        await service.SendScheduledRecoveryEmailsAsync();

        publisherMock.Verify(
            p => p.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SendScheduledRecoveryEmails_ReminderDue_IncrementsCounter()
    {
        SeedEnabledRecoveryEmailConfig(Constants.EmailTopics.CheckoutAbandonedReminder);
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddDays(-2),
            BasketTotal = 100m,
            RecoveryEmailsSent = 1,
            LastRecoveryEmailSentUtc = DateTime.UtcNow.AddHours(-25)
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.SendScheduledRecoveryEmailsAsync();

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.RecoveryEmailsSent.ShouldBe(2);
        record.LastRecoveryEmailSentUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task SendScheduledRecoveryEmails_NotDue_DoesNotIncrementCounter()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddMinutes(-10),
            BasketTotal = 100m,
            RecoveryEmailsSent = 0
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.SendScheduledRecoveryEmailsAsync();

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.RecoveryEmailsSent.ShouldBe(0);
        record.LastRecoveryEmailSentUtc.ShouldBeNull();
    }

    [Fact]
    public async Task SendScheduledRecoveryEmails_FinalEmailDue_IncrementsCounter()
    {
        SeedEnabledRecoveryEmailConfig(Constants.EmailTopics.CheckoutAbandonedFinal);
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddDays(-4),
            BasketTotal = 100m,
            RecoveryEmailsSent = 2,
            LastRecoveryEmailSentUtc = DateTime.UtcNow.AddHours(-49)
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.SendScheduledRecoveryEmailsAsync();

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.RecoveryEmailsSent.ShouldBe(3);
        record.LastRecoveryEmailSentUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task SendScheduledRecoveryEmails_RequireMarketingConsent_SkipsUnconsentedAndSendsConsented()
    {
        SeedEnabledRecoveryEmailConfig(Constants.EmailTopics.CheckoutAbandonedFirst);
        var unconsented = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "noconsent@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 100m,
            AcceptsMarketing = false
        };
        var consented = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "consented@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 100m,
            AcceptsMarketing = true
        };
        _fixture.DbContext.AbandonedCheckouts.AddRange(unconsented, consented);
        await _fixture.DbContext.SaveChangesAsync();

        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            publisherMock.Object,
            Options.Create(new AbandonedCheckoutSettings { RequireMarketingConsent = true }),
            _fixture.GetService<IOptions<Merchello.Core.Shared.Models.MerchelloSettings>>(),
            _fixture.GetService<ILogger<AbandonedCheckoutService>>());

        await service.SendScheduledRecoveryEmailsAsync();

        (await service.GetByIdAsync(unconsented.Id))!.RecoveryEmailsSent.ShouldBe(0);
        (await service.GetByIdAsync(consented.Id))!.RecoveryEmailsSent.ShouldBe(1);
    }

    [Fact]
    public async Task SendScheduledRecoveryEmails_MaxRecoveryEmailsZero_SendsNothing()
    {
        SeedEnabledRecoveryEmailConfig(Constants.EmailTopics.CheckoutAbandonedFirst);
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "capped@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-3),
            BasketTotal = 100m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        var service = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            publisherMock.Object,
            Options.Create(new AbandonedCheckoutSettings { MaxRecoveryEmails = 0 }),
            _fixture.GetService<IOptions<Merchello.Core.Shared.Models.MerchelloSettings>>(),
            _fixture.GetService<ILogger<AbandonedCheckoutService>>());

        await service.SendScheduledRecoveryEmailsAsync();

        publisherMock.Verify(
            p => p.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
        (await service.GetByIdAsync(abandoned.Id))!.RecoveryEmailsSent.ShouldBe(0);
    }

    [Fact]
    public async Task UnsubscribeAsync_BlocksRecoveryEmails_AndReOptInRestoresEligibility()
    {
        SeedEnabledRecoveryEmailConfig(Constants.EmailTopics.CheckoutAbandonedFirst);
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        var abandoned = new AbandonedCheckout
        {
            BasketId = basket.Id,
            Email = "optout@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 100m,
            RecoveryEmailsSent = 0
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        CheckoutAbandonedFirstNotification? captured = null;
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CheckoutAbandonedFirstNotification, CancellationToken>((n, _) => captured = n)
            .Returns(Task.CompletedTask);

        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var service = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            publisherMock.Object,
            _fixture.GetService<IOptions<AbandonedCheckoutSettings>>(),
            _fixture.GetService<IOptions<Merchello.Core.Shared.Models.MerchelloSettings>>(),
            _fixture.GetService<ILogger<AbandonedCheckoutService>>(),
            dataProtectionProvider: dataProtectionProvider);

        await service.SendScheduledRecoveryEmailsAsync();

        captured.ShouldNotBeNull();
        captured!.UnsubscribeLink.ShouldNotBeNullOrWhiteSpace();
        var uri = new Uri(captured.UnsubscribeLink!);
        var token = Uri.UnescapeDataString(uri.Query.Split("token=")[1]);

        var unsubResult = await service.UnsubscribeAsync(token);
        unsubResult.Success.ShouldBeTrue();
        unsubResult.UpdatedCount.ShouldBe(1);

        var afterUnsub = await service.GetByIdAsync(abandoned.Id);
        afterUnsub!.IsUnsubscribed.ShouldBeTrue();
        afterUnsub.DateUnsubscribedUtc.ShouldNotBeNull();

        // Resend must reject unsubscribed customer
        var resendResult = await service.ResendRecoveryEmailAsync(abandoned.Id);
        resendResult.Success.ShouldBeFalse();

        // Explicit re-opt-in clears IsUnsubscribed
        await service.TrackCheckoutActivityAsync(basket, "optout@test.com", acceptsMarketing: true);
        var afterReOptIn = await service.GetByIdAsync(abandoned.Id);
        afterReOptIn!.IsUnsubscribed.ShouldBeFalse();
        afterReOptIn.AcceptsMarketing.ShouldBeTrue();
    }

    [Fact]
    public async Task CompleteCheckoutForBasketAsync_SuppressesOtherOpenCheckoutsForSameEmail()
    {
        var basket1 = SeedBasket();
        var basket2 = SeedBasket();
        var invoiceId = Guid.NewGuid();
        var primary = new AbandonedCheckout
        {
            BasketId = basket1,
            Email = "multi@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-3),
            BasketTotal = 100m
        };
        var sibling = new AbandonedCheckout
        {
            BasketId = basket2,
            Email = "multi@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            RecoveryToken = "sibling-token",
            BasketTotal = 80m
        };
        _fixture.DbContext.AbandonedCheckouts.AddRange(primary, sibling);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.CompleteCheckoutForBasketAsync(basket1, invoiceId, null, "multi@test.com");

        var primaryAfter = await _service.GetByIdAsync(primary.Id);
        primaryAfter!.Status.ShouldBe(AbandonedCheckoutStatus.Converted);
        primaryAfter.RecoveredInvoiceId.ShouldBe(invoiceId);

        var siblingAfter = await _service.GetByIdAsync(sibling.Id);
        siblingAfter!.Status.ShouldBe(AbandonedCheckoutStatus.Expired);
        siblingAfter.RecoveryToken.ShouldBeNull();
    }

    [Fact]
    public async Task ExpireAsync_MarksCheckoutExpiredAndClearsToken()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "expireme@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-4),
            RecoveryToken = "token-to-revoke",
            BasketTotal = 60m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var result = await _service.ExpireAsync(abandoned.Id);
        result.Success.ShouldBeTrue();

        var after = await _service.GetByIdAsync(abandoned.Id);
        after!.Status.ShouldBe(AbandonedCheckoutStatus.Expired);
        after.DateExpired.ShouldNotBeNull();
        after.RecoveryToken.ShouldBeNull();
    }

    [Fact]
    public async Task SendScheduledRecoveryEmails_RecentConfirmedOrderForSameEmail_SuppressesRecoveryAndConverts()
    {
        SeedEnabledRecoveryEmailConfig(Constants.EmailTopics.CheckoutAbandonedFirst);
        var builder = _fixture.CreateDataBuilder();
        var abandonedAt = DateTime.UtcNow.AddHours(-2);

        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "alreadybought@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = abandonedAt,
            BasketTotal = 100m,
            RecoveryEmailsSent = 0
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);

        var invoice = builder.CreateInvoice(customerEmail: "alreadybought@test.com", total: 100m);
        invoice.DateCreated = DateTime.UtcNow.AddMinutes(-30);
        _fixture.DbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 100m,
            CurrencyCode = "USD",
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            DateCreated = DateTime.UtcNow.AddMinutes(-30)
        });
        await builder.SaveChangesAsync();

        await _service.SendScheduledRecoveryEmailsAsync();

        var after = await _service.GetByIdAsync(abandoned.Id);
        after!.Status.ShouldBe(AbandonedCheckoutStatus.Converted);
        after.RecoveredInvoiceId.ShouldBe(invoice.Id);
        after.RecoveryEmailsSent.ShouldBe(0);
    }

    #endregion

    #region ExpireOldRecoveriesAsync

    [Fact]
    public async Task ExpireOldRecoveries_OldAbandoned_MarksAsExpired()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddDays(-31),
            BasketTotal = 50m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.ExpireOldRecoveriesAsync(TimeSpan.FromDays(30));

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.Status.ShouldBe(AbandonedCheckoutStatus.Expired);
        record.DateExpired.ShouldNotBeNull();
    }

    [Fact]
    public async Task ExpireOldRecoveries_RecentAbandoned_RemainsAbandoned()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddDays(-5),
            BasketTotal = 50m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.ExpireOldRecoveriesAsync(TimeSpan.FromDays(30));

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
    }

    #endregion

    #region MarkAsRecoveredAsync / MarkAsConvertedAsync

    [Fact]
    public async Task MarkAsRecovered_UpdatesStatus()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            BasketTotal = 75m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.MarkAsRecoveredAsync(abandoned.Id);

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.Status.ShouldBe(AbandonedCheckoutStatus.Recovered);
        record.DateRecovered.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(AbandonedCheckoutStatus.Converted)]
    [InlineData(AbandonedCheckoutStatus.Expired)]
    public async Task MarkAsRecovered_FinishedCheckout_StaysAsItIs(AbandonedCheckoutStatus status)
    {
        var checkout = new AbandonedCheckout { BasketId = SeedBasket(), Email = "customer@test.com", Status = status };
        _fixture.DbContext.AbandonedCheckouts.Add(checkout);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.MarkAsRecoveredAsync(checkout.Id);

        var record = await _service.GetByIdAsync(checkout.Id);
        record!.Status.ShouldBe(status);
        record.DateRecovered.ShouldBeNull();
    }

    [Fact]
    public async Task MarkAsConverted_UpdatesStatusAndInvoiceId()
    {
        var invoiceId = Guid.NewGuid();
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Recovered,
            BasketTotal = 75m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        await _service.MarkAsConvertedAsync(abandoned.Id, invoiceId);

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.Status.ShouldBe(AbandonedCheckoutStatus.Converted);
        record.RecoveredInvoiceId.ShouldBe(invoiceId);
        record.DateConverted.ShouldNotBeNull();
    }

    [Fact]
    public async Task MarkRecoveryEmailSent_IncrementsCountAndTimestamp()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 75m,
            RecoveryEmailsSent = 1
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var sentAt = DateTime.UtcNow.AddMinutes(-5);
        var updated = await _service.MarkRecoveryEmailSentAsync(abandoned.Id, sentAt);

        updated.ShouldBeTrue();
        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.RecoveryEmailsSent.ShouldBe(2);
        record.LastRecoveryEmailSentUtc.ShouldBe(sentAt);
    }

    #endregion

    #region GenerateRecoveryLinkAsync

    [Fact]
    public async Task GenerateRecoveryLink_CreatesTokenAndReturnsUrl()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 100m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var link = await _service.GenerateRecoveryLinkAsync(abandoned.Id);

        link.ShouldNotBeNullOrEmpty();
        link.ShouldStartWith("https://example.com/checkout/recover/");

        var record = await _service.GetByIdAsync(abandoned.Id);
        record.ShouldNotBeNull();
        record.RecoveryToken.ShouldNotBeNullOrEmpty();
        record.RecoveryTokenExpiresUtc.ShouldNotBeNull();
        record.RecoveryTokenExpiresUtc.Value.ShouldBeGreaterThan(DateTime.UtcNow);
    }

    [Fact]
    public async Task GenerateRecoveryLink_ExistingToken_ReusesToken()
    {
        var existingToken = "existing-recovery-token";
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 100m,
            RecoveryToken = existingToken,
            RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(15)
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var link = await _service.GenerateRecoveryLinkAsync(abandoned.Id);

        link.ShouldContain(existingToken);
    }

    [Fact]
    public async Task GenerateRecoveryLink_ExpiredToken_RegeneratesToken()
    {
        var expiredToken = "expired-token";
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 100m,
            RecoveryToken = expiredToken,
            RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(-1) // Expired
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var link = await _service.GenerateRecoveryLinkAsync(abandoned.Id);

        link.ShouldNotContain(expiredToken);
    }

    [Fact]
    public async Task GenerateRecoveryLink_NonExistentId_Throws()
    {
        await Should.ThrowAsync<InvalidOperationException>(
            () => _service.GenerateRecoveryLinkAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task GenerateRecoveryLink_RelativeBase_UsesWebsiteUrl()
    {
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 100m
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var relativeBaseService = new AbandonedCheckoutService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new AbandonedCheckoutSettings
            {
                RecoveryUrlBase = "/checkout/recover"
            }),
            Options.Create(_fixture.GetService<IOptions<Merchello.Core.Shared.Models.MerchelloSettings>>().Value),
            _fixture.GetService<ILogger<AbandonedCheckoutService>>());

        var link = await relativeBaseService.GenerateRecoveryLinkAsync(abandoned.Id);

        link.ShouldStartWith("https://test.example.com/checkout/recover/");
    }

    #endregion

    #region GetByRecoveryTokenAsync

    [Fact]
    public async Task GetByRecoveryToken_ExistingToken_ReturnsRecord()
    {
        var token = "test-recovery-token-123";
        var abandoned = new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "customer@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            BasketTotal = 100m,
            RecoveryToken = token
        };
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();

        var result = await _service.GetByRecoveryTokenAsync(token);

        result.ShouldNotBeNull();
        result.Id.ShouldBe(abandoned.Id);
    }

    [Fact]
    public async Task GetByRecoveryToken_NonExistentToken_ReturnsNull()
    {
        var result = await _service.GetByRecoveryTokenAsync("nonexistent");
        result.ShouldBeNull();
    }

    #endregion

    #region GetPagedAsync

    [Fact]
    public async Task GetPaged_ReturnsPagedResults()
    {
        for (var i = 0; i < 5; i++)
        {
            _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
            {
                BasketId = SeedBasket(),
                Email = $"user{i}@test.com",
                Status = AbandonedCheckoutStatus.Abandoned,
                DateAbandoned = DateTime.UtcNow.AddHours(-(i + 1)),
                BasketTotal = (i + 1) * 25m
            });
        }
        await _fixture.DbContext.SaveChangesAsync();

        var result = await _service.GetPagedAsync(new AbandonedCheckoutQueryParameters
        {
            Page = 1,
            PageSize = 3
        });

        result.Items.Count.ShouldBe(3);
        result.TotalItems.ShouldBe(5);
        result.TotalPages.ShouldBe(2);
    }

    [Fact]
    public async Task GetPaged_FilterByStatus_ReturnsFiltered()
    {
        _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "active@test.com",
            Status = AbandonedCheckoutStatus.Active,
            BasketTotal = 50m
        });
        _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "abandoned@test.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow.AddHours(-1),
            BasketTotal = 75m
        });
        await _fixture.DbContext.SaveChangesAsync();

        var result = await _service.GetPagedAsync(new AbandonedCheckoutQueryParameters
        {
            Status = AbandonedCheckoutStatus.Abandoned
        });

        result.Items.Count.ShouldBe(1);
        result.Items[0].CustomerEmail.ShouldBe("abandoned@test.com");
    }

    [Fact]
    public async Task GetPaged_SearchByEmail_ReturnsMatches()
    {
        _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "john@example.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow,
            BasketTotal = 50m
        });
        _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
        {
            BasketId = SeedBasket(),
            Email = "jane@other.com",
            Status = AbandonedCheckoutStatus.Abandoned,
            DateAbandoned = DateTime.UtcNow,
            BasketTotal = 75m
        });
        await _fixture.DbContext.SaveChangesAsync();

        var result = await _service.GetPagedAsync(new AbandonedCheckoutQueryParameters
        {
            Search = "john"
        });

        result.Items.Count.ShouldBe(1);
        result.Items[0].CustomerEmail.ShouldBe("john@example.com");
    }

    [Fact]
    public async Task GetPaged_MinValueAndTotalSort_FiltersAndSortsWithoutSqliteCompareErrors()
    {
        _fixture.DbContext.AbandonedCheckouts.AddRange(
            new AbandonedCheckout
            {
                BasketId = SeedBasket(),
                Email = "low@test.com",
                Status = AbandonedCheckoutStatus.Abandoned,
                DateAbandoned = DateTime.UtcNow,
                BasketTotal = 9.99m
            },
            new AbandonedCheckout
            {
                BasketId = SeedBasket(),
                Email = "mid@test.com",
                Status = AbandonedCheckoutStatus.Abandoned,
                DateAbandoned = DateTime.UtcNow,
                BasketTotal = 19.99m
            },
            new AbandonedCheckout
            {
                BasketId = SeedBasket(),
                Email = "high@test.com",
                Status = AbandonedCheckoutStatus.Abandoned,
                DateAbandoned = DateTime.UtcNow,
                BasketTotal = 39.99m
            });

        await _fixture.DbContext.SaveChangesAsync();

        var result = await _service.GetPagedAsync(new AbandonedCheckoutQueryParameters
        {
            MinValue = 10m,
            OrderBy = AbandonedCheckoutOrderBy.Total,
            Descending = false,
            Page = 1,
            PageSize = 10
        });

        result.TotalItems.ShouldBe(2);
        result.Items.Count.ShouldBe(2);
        result.Items[0].BasketTotal.ShouldBe(19.99m);
        result.Items[1].BasketTotal.ShouldBe(39.99m);
    }

    #endregion

    #region GetStatsAsync

    [Fact]
    public async Task GetStats_CalculatesCorrectly()
    {
        var abandonedAt = DateTime.UtcNow.AddHours(-2);
        _fixture.DbContext.AbandonedCheckouts.AddRange(
            new AbandonedCheckout { BasketId = SeedBasket(), Email = "a@t.com", Status = AbandonedCheckoutStatus.Abandoned, DateAbandoned = abandonedAt, BasketTotal = 100m },
            new AbandonedCheckout { BasketId = SeedBasket(), Email = "b@t.com", Status = AbandonedCheckoutStatus.Recovered, DateAbandoned = abandonedAt, DateRecovered = DateTime.UtcNow.AddHours(-1), BasketTotal = 200m },
            new AbandonedCheckout { BasketId = SeedBasket(), Email = "c@t.com", Status = AbandonedCheckoutStatus.Converted, DateAbandoned = abandonedAt, DateConverted = DateTime.UtcNow, BasketTotal = 300m },
            new AbandonedCheckout { BasketId = SeedBasket(), Email = "e@t.com", Status = AbandonedCheckoutStatus.Expired, DateAbandoned = abandonedAt.AddDays(-31), DateExpired = DateTime.UtcNow, BasketTotal = 400m },
            // Active (not yet abandoned) and legacy never-abandoned Converted (DateAbandoned == null && DateRecovered == null) must be excluded
            new AbandonedCheckout { BasketId = SeedBasket(), Email = "d@t.com", Status = AbandonedCheckoutStatus.Active, BasketTotal = 50m },
            new AbandonedCheckout { BasketId = SeedBasket(), Email = "legacy@t.com", Status = AbandonedCheckoutStatus.Converted, BasketTotal = 999m }
        );
        await _fixture.DbContext.SaveChangesAsync();

        var stats = await _service.GetStatsAsync();

        stats.TotalAbandoned.ShouldBe(4); // abandoned + recovered + converted + expired
        stats.TotalRecovered.ShouldBe(2); // recovered + converted
        stats.TotalConverted.ShouldBe(1);
        stats.TotalValueAbandoned.ShouldBe(1000m); // 100 + 200 + 300 + 400
        stats.TotalValueRecovered.ShouldBe(300m); // only genuinely abandoned converted value
    }

    [Fact]
    public async Task GetStats_EmptyDatabase_ReturnsZeros()
    {
        var stats = await _service.GetStatsAsync();

        stats.TotalAbandoned.ShouldBe(0);
        stats.TotalRecovered.ShouldBe(0);
        stats.TotalConverted.ShouldBe(0);
        stats.RecoveryRate.ShouldBe(0);
        stats.ConversionRate.ShouldBe(0);
    }

    #endregion

    private Basket CreateTestBasket()
    {
        var basket = _basketFactory.Create(null, "GBP", _currencyService.GetCurrency("GBP").Symbol);
        var lineItem = LineItemFactory.CreateCustomLineItem(
            Guid.Empty,
            "Test Product",
            "TEST-001",
            100m,
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m);
        lineItem.LineItemType = LineItemType.Product;
        lineItem.OrderId = null;
        basket.LineItems.Add(lineItem);
        basket.SubTotal = 100m;
        basket.Total = 100m;

        basket.BillingAddress = _addressFactory.CreateFromFormData(
            firstName: "John",
            lastName: "Doe",
            address1: "123 Main St",
            address2: null,
            city: "London",
            postalCode: "SW1A 1AA",
            countryCode: "GB",
            regionCode: null,
            phone: null,
            email: "customer@test.com");
        basket.ShippingAddress = _addressFactory.CreateFromFormData(
            firstName: "John",
            lastName: "Doe",
            address1: "123 Main St",
            address2: null,
            city: "London",
            postalCode: "SW1A 1AA",
            countryCode: "GB",
            regionCode: null,
            phone: null,
            email: null);
        return basket;
    }

    /// <summary>
    /// Seeds a minimal basket in the database and returns its ID.
    /// Required because AbandonedCheckout.BasketId has an FK to Basket.
    /// </summary>
    private Guid SeedBasket()
    {
        var basket = CreateTestBasket();
        _fixture.DbContext.Baskets.Add(basket);
        _fixture.DbContext.SaveChanges();
        return basket.Id;
    }

    private void SeedEnabledRecoveryEmailConfig(string topic)
    {
        _fixture.DbContext.EmailConfigurations.Add(new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = $"Recovery {topic}",
            Topic = topic,
            Enabled = true,
            TemplatePath = "AbandonedCartFirst.cshtml",
            ToExpression = "{{email}}",
            SubjectExpression = "You left items behind"
        });
        _fixture.DbContext.SaveChanges();
    }
}
