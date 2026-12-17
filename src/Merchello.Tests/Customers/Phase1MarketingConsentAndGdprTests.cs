using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Email.Services;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Models;
using Merchello.Routing;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Customers;

[Collection("Integration Tests")]
public class Phase1MarketingConsentAndGdprTests
{
    private readonly ServiceTestFixture _fixture;

    public Phase1MarketingConsentAndGdprTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private (CustomerService Service, Mock<IMerchelloNotificationPublisher> Notifications, IDataProtectionProvider DataProtection)
        CreateCustomerService(bool requireDoubleOptIn = false)
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var factory = _fixture.GetService<CustomerFactory>();
        var notificationMock = new Mock<IMerchelloNotificationPublisher>();
        var dataProtection = new EphemeralDataProtectionProvider();

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    Store = new StoreSettings
                    {
                        Name = "Test Store",
                        WebsiteUrl = "https://shop.example.com"
                    }
                },
                Checkout = new CheckoutSettings
                {
                    RequireMarketingDoubleOptIn = requireDoubleOptIn
                }
            });

        var auditTrailFactory = _fixture.GetService<AuditTrailEntryFactory>();
        var service = new CustomerService(
            scopeProvider,
            factory,
            notificationMock.Object,
            NullLogger<CustomerService>.Instance,
            dataProtectionProvider: dataProtection,
            storeSettingsService: storeSettingsMock.Object,
            merchelloSettings: Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings
                {
                    Name = "Test Store",
                    WebsiteUrl = "https://shop.example.com"
                }
            }),
            auditTrailEntryFactory: auditTrailFactory);

        return (service, notificationMock, dataProtection);
    }

    [Fact]
    public async Task GetOrCreateByEmailAsync_ExplicitOptOut_OverridesPreviousOptIn_AndStampsAuditFields()
    {
        var (customerService, _, _) = CreateCustomerService(requireDoubleOptIn: false);

        var created = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "optout@example.com",
            BillingAddress = new Address { Name = "Alice Tester", Email = "optout@example.com" },
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout
        });

        created.AcceptsMarketing.ShouldBeTrue();
        created.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.SingleOptIn);
        created.MarketingConsentSource.ShouldBe(Constants.MarketingConsentSources.Checkout);
        created.AcceptsMarketingUpdatedAtUtc.ShouldNotBeNull();
        var initialTimestamp = created.AcceptsMarketingUpdatedAtUtc.Value;

        await Task.Delay(25);

        // Explicit opt-out on a subsequent checkout must NOT be blocked by a one-way ratchet
        var optedOut = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "optout@example.com",
            BillingAddress = new Address { Name = "Alice Tester", Email = "optout@example.com" },
            AcceptsMarketing = false,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout
        });

        optedOut.Id.ShouldBe(created.Id);
        optedOut.AcceptsMarketing.ShouldBeFalse();
        optedOut.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);
        optedOut.MarketingConsentSource.ShouldBe(Constants.MarketingConsentSources.Checkout);
        optedOut.AcceptsMarketingUpdatedAtUtc.ShouldNotBeNull();
        optedOut.AcceptsMarketingUpdatedAtUtc.Value.ShouldBeGreaterThanOrEqualTo(initialTimestamp);
    }

    [Fact]
    public async Task GetOrCreateByEmailAsync_OmittedAcceptsMarketing_PreservesExistingConsent()
    {
        var (customerService, _, _) = CreateCustomerService(requireDoubleOptIn: false);

        var created = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "preserve@example.com",
            BillingAddress = new Address { Name = "Bob Shopper", Email = "preserve@example.com" },
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout
        });
        created.AcceptsMarketing.ShouldBeTrue();

        // Callers that omit AcceptsMarketing (e.g., sign-in, manual/draft order) must preserve existing consent
        var fetched = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "preserve@example.com",
            BillingAddress = new Address { Name = "Bob Shopper", Email = "preserve@example.com" }
        });

        fetched.Id.ShouldBe(created.Id);
        fetched.AcceptsMarketing.ShouldBeTrue();
        fetched.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.SingleOptIn);
    }

    [Fact]
    public async Task DoubleOptInDisabledByDefault_AppliesSingleOptInWithoutSendingConfirmationEmail()
    {
        // Default CheckoutSettings.RequireMarketingDoubleOptIn must be false (opt-in only, never forced)
        new CheckoutSettings().RequireMarketingDoubleOptIn.ShouldBeFalse();
        new MerchelloStoreCheckoutSettings().RequireMarketingDoubleOptIn.ShouldBeFalse();

        var (customerService, notificationMock, _) = CreateCustomerService(requireDoubleOptIn: false);

        var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "singleoptin@example.com",
            BillingAddress = new Address { Name = "Cara Single", Email = "singleoptin@example.com" },
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout,
            HonorDoubleOptIn = true
        });

        customer.AcceptsMarketing.ShouldBeTrue();
        customer.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.SingleOptIn);
        notificationMock.Verify(
            x => x.PublishAsync(It.IsAny<CustomerMarketingConfirmationRequestedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DoubleOptInEnabled_KeepsPendingUntilConfirmed_ThenActivatesConfirmedOptIn()
    {
        var (customerService, notificationMock, _) = CreateCustomerService(requireDoubleOptIn: true);

        CustomerMarketingConfirmationRequestedNotification? capturedNotification = null;
        notificationMock
            .Setup(x => x.PublishAsync(It.IsAny<CustomerMarketingConfirmationRequestedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CustomerMarketingConfirmationRequestedNotification, CancellationToken>((n, _) => capturedNotification = n)
            .Returns(Task.CompletedTask);

        // 1. Customer opts in at checkout while double opt-in is enabled
        var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "doubleoptin@example.com",
            BillingAddress = new Address { Name = "Dina Double", Email = "doubleoptin@example.com" },
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout,
            HonorDoubleOptIn = true
        });

        customer.AcceptsMarketing.ShouldBeFalse();
        customer.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.PendingConfirmation);
        customer.MarketingConsentSource.ShouldBe(Constants.MarketingConsentSources.Checkout);
        customer.AcceptsMarketingUpdatedAtUtc.ShouldNotBeNull();

        capturedNotification.ShouldNotBeNull();
        capturedNotification.Customer.Id.ShouldBe(customer.Id);
        capturedNotification.ConfirmationToken.ShouldNotBeNullOrWhiteSpace();
        capturedNotification.ConfirmationUrl.ShouldStartWith("https://shop.example.com/marketing/confirm?token=");

        // 2. Tampered token must be rejected
        var invalidResult = await customerService.ConfirmMarketingOptInAsync("tampered-token-value");
        invalidResult.Success.ShouldBeFalse();

        // 3. Valid token activates confirmed opt-in
        var confirmResult = await customerService.ConfirmMarketingOptInAsync(capturedNotification.ConfirmationToken);
        confirmResult.Success.ShouldBeTrue();
        confirmResult.AlreadyConfirmed.ShouldBeFalse();
        confirmResult.CustomerId.ShouldBe(customer.Id);

        var confirmedCustomer = await customerService.GetByIdAsync(customer.Id);
        confirmedCustomer.ShouldNotBeNull();
        confirmedCustomer.AcceptsMarketing.ShouldBeTrue();
        confirmedCustomer.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.ConfirmedOptIn);
        confirmedCustomer.MarketingConsentSource.ShouldBe(Constants.MarketingConsentSources.DoubleOptInConfirmation);

        // 4. Replaying the same confirmation link is idempotent
        var replayResult = await customerService.ConfirmMarketingOptInAsync(capturedNotification.ConfirmationToken);
        replayResult.Success.ShouldBeTrue();
        replayResult.AlreadyConfirmed.ShouldBeTrue();

        // 5. Explicit opt-out remains immediate single-step even when double opt-in is enabled
        var optOutResult = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customer.Id,
            AcceptsMarketing = false,
            MarketingConsentSource = Constants.MarketingConsentSources.AccountPortal,
            HonorDoubleOptIn = true
        });
        optOutResult.Success.ShouldBeTrue();
        optOutResult.ResultObject!.AcceptsMarketing.ShouldBeFalse();
        optOutResult.ResultObject!.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);
        optOutResult.ResultObject!.MarketingConsentSource.ShouldBe(Constants.MarketingConsentSources.AccountPortal);
    }

    [Fact]
    public async Task CustomerMarketingConsentController_GetRendersConfirmationPage_PostConfirmsSubscription()
    {
        var (customerService, notificationMock, _) = CreateCustomerService(requireDoubleOptIn: true);

        CustomerMarketingConfirmationRequestedNotification? captured = null;
        notificationMock
            .Setup(x => x.PublishAsync(It.IsAny<CustomerMarketingConfirmationRequestedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CustomerMarketingConfirmationRequestedNotification, CancellationToken>((n, _) => captured = n)
            .Returns(Task.CompletedTask);

        var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "controller@example.com",
            BillingAddress = new Address { Name = "Eve Controller", Email = "controller@example.com" },
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout,
            HonorDoubleOptIn = true
        });
        captured.ShouldNotBeNull();

        var controller = new CustomerMarketingConsentController(
            customerService,
            Options.Create(new CheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<CustomerMarketingConsentController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // GET must NOT confirm consent (protects against email link scanners)
        var getResult = await controller.Index(captured.ConfirmationToken, CancellationToken.None);
        var getView = getResult.ShouldBeOfType<ViewResult>();
        var getModel = getView.Model.ShouldBeOfType<MarketingConsentConfirmViewModel>();
        getModel.IsProcessed.ShouldBeFalse();
        getModel.Token.ShouldBe(captured.ConfirmationToken);

        var stillPending = await customerService.GetByIdAsync(customer.Id);
        stillPending!.AcceptsMarketing.ShouldBeFalse();
        stillPending.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.PendingConfirmation);

        // POST confirms subscription
        var postResult = await controller.Confirm(null, captured.ConfirmationToken, CancellationToken.None);
        var postView = postResult.ShouldBeOfType<ViewResult>();
        var postModel = postView.Model.ShouldBeOfType<MarketingConsentConfirmViewModel>();
        postModel.IsProcessed.ShouldBeTrue();
        postModel.IsSuccess.ShouldBeTrue();

        var confirmed = await customerService.GetByIdAsync(customer.Id);
        confirmed!.AcceptsMarketing.ShouldBeTrue();
        confirmed.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.ConfirmedOptIn);
    }

    [Fact]
    public async Task AbandonedCheckoutUnsubscribe_PropagatesOptOutToMatchingCustomer_AndPublishesSavedNotification()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(email: "unsub@example.com", firstName: "Frank", lastName: "Unsub");
        customer.AcceptsMarketing = true;
        customer.MarketingOptInLevel = MarketingOptInLevel.SingleOptIn;
        customer.MarketingConsentSource = Constants.MarketingConsentSources.Checkout;
        customer.AcceptsMarketingUpdatedAtUtc = DateTime.UtcNow.AddDays(-2);
        await dataBuilder.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var dataProtection = new EphemeralDataProtectionProvider();
        var notificationMock = new Mock<IMerchelloNotificationPublisher>();

        var abandonedService = new AbandonedCheckoutService(
            scopeProvider,
            notificationMock.Object,
            Options.Create(new AbandonedCheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<AbandonedCheckoutService>.Instance,
            dataProtectionProvider: dataProtection);

        var protector = dataProtection.CreateProtector("Merchello.AbandonedCheckout.Unsubscribe.v1");
        var token = protector.Protect(JsonSerializer.Serialize(new
        {
            checkoutId = Guid.NewGuid(),
            email = "unsub@example.com"
        }));

        var unsubResult = await abandonedService.UnsubscribeAsync(token);
        unsubResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var refreshed = await _fixture.DbContext.Customers.AsNoTracking().FirstAsync(c => c.Id == customer.Id);
        refreshed.AcceptsMarketing.ShouldBeFalse();
        refreshed.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);
        refreshed.MarketingConsentSource.ShouldBe(Constants.MarketingConsentSources.AbandonedCheckoutUnsubscribe);
        refreshed.AcceptsMarketingUpdatedAtUtc.ShouldNotBeNull();

        notificationMock.Verify(
            x => x.PublishAsync(
                It.Is<CustomerSavedNotification>(n => n.Customer.Id == customer.Id && !n.Customer.AcceptsMarketing),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CheckoutSessionService_PreserveExistingMarketingPreference_DoesNotOverwriteOptInToFalse()
    {
        var sessionService = _fixture.GetService<ICheckoutSessionService>();
        var basketId = Guid.NewGuid();
        var address = new Address
        {
            Name = "Grace Express",
            Email = "grace@example.com",
            AddressOne = "1 High Street",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB"
        };

        // 1. Shopper checks marketing box on standard checkout
        await sessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basketId,
            Billing = address,
            Shipping = address,
            SameAsBilling = true,
            AcceptsMarketing = true,
            HasExplicitMarketingPreference = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout
        });
        var optedInSession = await sessionService.GetSessionAsync(basketId);
        optedInSession.AcceptsMarketing.ShouldBeTrue();
        optedInSession.HasExplicitMarketingPreference.ShouldBe(true);

        // 2. Express checkout / recovery saves addresses without an explicit marketing checkbox
        await sessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basketId,
            Billing = address,
            Shipping = address,
            SameAsBilling = true,
            AcceptsMarketing = false,
            PreserveExistingMarketingPreference = true,
            HasExplicitMarketingPreference = false,
            MarketingConsentSource = Constants.MarketingConsentSources.ExpressCheckout
        });
        var preservedSession = await sessionService.GetSessionAsync(basketId);

        preservedSession.AcceptsMarketing.ShouldBeTrue();
        preservedSession.HasExplicitMarketingPreference.ShouldBe(true);
        preservedSession.MarketingConsentSource.ShouldBe(Constants.MarketingConsentSources.Checkout);
    }

    [Fact]
    public async Task UpgradeCompatibility_LegacyCustomerRowWithNullAuditFields_ReadsExportsAndErasesCleanly()
    {
        // Simulate a legacy pre-Phase-1 customer row upgraded with NULL audit columns and MarketingOptInLevel = 0
        var dataBuilder = _fixture.CreateDataBuilder();
        var legacyCustomer = dataBuilder.CreateCustomer(email: "legacy@example.com", firstName: "Legacy", lastName: "Buyer");
        legacyCustomer.AcceptsMarketing = true;
        legacyCustomer.AcceptsMarketingUpdatedAtUtc = null;
        legacyCustomer.MarketingConsentSource = null;
        legacyCustomer.MarketingOptInLevel = MarketingOptInLevel.Unknown;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var customerService = _fixture.GetService<ICustomerService>();
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();

        // 1. Customer DTO maps legacy row cleanly without null errors
        var dto = await customerService.GetDtoByIdAsync(legacyCustomer.Id);
        dto.ShouldNotBeNull();
        dto.AcceptsMarketing.ShouldBeTrue();
        dto.AcceptsMarketingUpdatedAtUtc.ShouldBeNull();
        dto.MarketingConsentSource.ShouldBeNull();
        dto.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);

        // 2. DSAR export includes legacy consent state cleanly
        var export = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = legacyCustomer.Id
        });
        export.Success.ShouldBeTrue();
        export.ResultObject!.Profile.AcceptsMarketing.ShouldBeTrue();
        export.ResultObject!.Profile.AcceptsMarketingUpdatedAtUtc.ShouldBeNull();
        export.ResultObject!.Profile.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);

        // 3. GDPR erasure clears marketing consent and records erasure audit metadata
        var erase = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = legacyCustomer.Id,
            Reason = "Customer GDPR erasure request",
            ConfirmationEmail = "legacy@example.com",
            ActorUserEmail = "admin@example.com"
        });
        erase.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var erased = await _fixture.DbContext.Customers.AsNoTracking().FirstAsync(c => c.Id == legacyCustomer.Id);
        erased.IsAnonymized.ShouldBeTrue();
        erased.AcceptsMarketing.ShouldBeFalse();
        erased.MarketingConsentSource.ShouldBe(Constants.MarketingConsentSources.GdprErasure);
        erased.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);
        erased.AcceptsMarketingUpdatedAtUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task DoubleOptIn_TokenReplayAfterExplicitOptOutOrResend_IsStrictlyRejectedAsSuperseded()
    {
        var (customerService, notificationMock, _) = CreateCustomerService(requireDoubleOptIn: true);

        var notifications = new List<CustomerMarketingConfirmationRequestedNotification>();
        notificationMock
            .Setup(x => x.PublishAsync(It.IsAny<CustomerMarketingConfirmationRequestedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CustomerMarketingConfirmationRequestedNotification, CancellationToken>((n, _) => notifications.Add(n))
            .Returns(Task.CompletedTask);

        // 1. Initial opt-in creates PendingConfirmation and issues token #1
        var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "replay-guard@example.com",
            BillingAddress = new Address { Name = "Replay Guard", Email = "replay-guard@example.com" },
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout,
            HonorDoubleOptIn = true
        });
        notifications.Count.ShouldBe(1);
        var token1 = notifications[0].ConfirmationToken;

        // 2. Resending supersedes token #1 and issues token #2
        var resendResult = await customerService.ResendMarketingConfirmationAsync(customer.Id);
        resendResult.Success.ShouldBeTrue();
        notifications.Count.ShouldBe(2);
        var token2 = notifications[1].ConfirmationToken;
        token2.ShouldNotBe(token1);

        var oldTokenConfirm = await customerService.ConfirmMarketingOptInAsync(token1);
        oldTokenConfirm.Success.ShouldBeFalse();
        oldTokenConfirm.Status.ShouldBe(MarketingConsentConfirmationStatus.Superseded);

        // 3. Token #2 confirms subscription
        var confirm2 = await customerService.ConfirmMarketingOptInAsync(token2);
        confirm2.Success.ShouldBeTrue();
        confirm2.Status.ShouldBe(MarketingConsentConfirmationStatus.Confirmed);

        // 4. Explicit opt-out immediately revokes consent
        var optOut = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customer.Id,
            AcceptsMarketing = false,
            MarketingConsentSource = Constants.MarketingConsentSources.AccountPortal,
            HonorDoubleOptIn = true
        });
        optOut.Success.ShouldBeTrue();
        optOut.ResultObject!.AcceptsMarketing.ShouldBeFalse();

        // 5. Replaying token #2 after explicit opt-out MUST be strictly rejected (P0-01!)
        var replayAfterOptOut = await customerService.ConfirmMarketingOptInAsync(token2);
        replayAfterOptOut.Success.ShouldBeFalse();
        replayAfterOptOut.Status.ShouldBe(MarketingConsentConfirmationStatus.Superseded);

        var reloaded = await customerService.GetByIdAsync(customer.Id);
        reloaded!.AcceptsMarketing.ShouldBeFalse();
        reloaded.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);

        // 6. Audit trail entries recorded full marketing consent lifecycle (P3-02)
        _fixture.DbContext.ChangeTracker.Clear();
        var auditEntries = await _fixture.DbContext.AuditTrailEntries
            .AsNoTracking()
            .Where(a => a.EntityType == "Customer" && a.EntityId == customer.Id && a.Source == "MarketingConsent")
            .OrderBy(a => a.DateCreated)
            .ToListAsync();
        auditEntries.Count.ShouldBeGreaterThanOrEqualTo(4);
    }

    [Fact]
    public async Task UpdateAsync_AndCheckout_PreservePendingConfirmationAndExistingSingleOptIn()
    {
        var (customerService, notificationMock, _) = CreateCustomerService(requireDoubleOptIn: true);

        // 1. Customer in PendingConfirmation: unrelated profile edit passing AcceptsMarketing=false must NOT wipe PendingConfirmation (P0-03 Sub-bug A)
        var pending = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "pending-keep@example.com",
            BillingAddress = new Address { Name = "Pending Keep", Email = "pending-keep@example.com" },
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout,
            HonorDoubleOptIn = true
        });
        pending.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.PendingConfirmation);

        var edited = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = pending.Id,
            FirstName = "Updated",
            AcceptsMarketing = false,
            MarketingConsentSource = Constants.MarketingConsentSources.AccountPortal,
            HonorDoubleOptIn = true
        });
        edited.Success.ShouldBeTrue();
        edited.ResultObject!.FirstName.ShouldBe("Updated");
        edited.ResultObject!.AcceptsMarketing.ShouldBeFalse();
        edited.ResultObject!.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.PendingConfirmation);

        // Explicit CancelPendingMarketingConfirmation clears PendingConfirmation cleanly
        var cancelled = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = pending.Id,
            AcceptsMarketing = false,
            CancelPendingMarketingConfirmation = true,
            MarketingConsentSource = Constants.MarketingConsentSources.AccountPortal,
            HonorDoubleOptIn = true
        });
        cancelled.Success.ShouldBeTrue();
        cancelled.ResultObject!.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.Unknown);

        // 2. Existing active SingleOptIn customer must NOT be downgraded when double opt-in is enabled (P0-03 Sub-bug B)
        var dataBuilder = _fixture.CreateDataBuilder();
        var existingSingle = dataBuilder.CreateCustomer(email: "single-active@example.com", firstName: "Existing", lastName: "Single");
        existingSingle.AcceptsMarketing = true;
        existingSingle.MarketingOptInLevel = MarketingOptInLevel.SingleOptIn;
        existingSingle.MarketingConsentSource = Constants.MarketingConsentSources.Checkout;
        existingSingle.AcceptsMarketingUpdatedAtUtc = DateTime.UtcNow.AddDays(-5);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        notificationMock.Invocations.Clear();

        // Subsequent checkout with AcceptsMarketing = true and double opt-in ON
        var afterCheckout = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "single-active@example.com",
            BillingAddress = new Address { Name = "Existing Single", Email = "single-active@example.com" },
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.Checkout,
            HonorDoubleOptIn = true
        });
        afterCheckout.AcceptsMarketing.ShouldBeTrue();
        afterCheckout.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.SingleOptIn);

        // Subsequent Account Portal profile save with AcceptsMarketing = true and double opt-in ON
        var afterProfileSave = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = existingSingle.Id,
            FirstName = "StillActive",
            AcceptsMarketing = true,
            MarketingConsentSource = Constants.MarketingConsentSources.AccountPortal,
            HonorDoubleOptIn = true
        });
        afterProfileSave.Success.ShouldBeTrue();
        afterProfileSave.ResultObject!.AcceptsMarketing.ShouldBeTrue();
        afterProfileSave.ResultObject!.MarketingOptInLevel.ShouldBe(MarketingOptInLevel.SingleOptIn);

        notificationMock.Verify(
            x => x.PublishAsync(It.IsAny<CustomerMarketingConfirmationRequestedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetPagedAsync_MarketingStatusFilter_ReturnsExactMatchingBuckets()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var cConfirmed = dataBuilder.CreateCustomer(email: "m-confirmed@example.com");
        cConfirmed.AcceptsMarketing = true;
        cConfirmed.MarketingOptInLevel = MarketingOptInLevel.ConfirmedOptIn;

        var cSingle = dataBuilder.CreateCustomer(email: "m-single@example.com");
        cSingle.AcceptsMarketing = true;
        cSingle.MarketingOptInLevel = MarketingOptInLevel.SingleOptIn;

        var cPending = dataBuilder.CreateCustomer(email: "m-pending@example.com");
        cPending.AcceptsMarketing = false;
        cPending.MarketingOptInLevel = MarketingOptInLevel.PendingConfirmation;

        var cUnsub = dataBuilder.CreateCustomer(email: "m-unsub@example.com");
        cUnsub.AcceptsMarketing = false;
        cUnsub.MarketingOptInLevel = MarketingOptInLevel.Unknown;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var customerService = _fixture.GetService<ICustomerService>();

        var confirmedPage = await customerService.GetPagedAsync(new CustomerQueryParameters { MarketingStatus = "confirmed" });
        confirmedPage.Items.Select(c => c.Id).ShouldBe([cConfirmed.Id]);

        var singlePage = await customerService.GetPagedAsync(new CustomerQueryParameters { MarketingStatus = "single" });
        singlePage.Items.Select(c => c.Id).ShouldBe([cSingle.Id]);

        var pendingPage = await customerService.GetPagedAsync(new CustomerQueryParameters { MarketingStatus = "pending" });
        pendingPage.Items.Select(c => c.Id).ShouldBe([cPending.Id]);

        var unsubPage = await customerService.GetPagedAsync(new CustomerQueryParameters { MarketingStatus = "unsubscribed" });
        unsubPage.Items.Select(c => c.Id).ShouldBe([cUnsub.Id]);
    }

    [Fact]
    public async Task MarketingConsentAndUnsubscribeControllers_EnforceSecurityHeadersAntiforgeryAndSafeStoreHomeUrl()
    {
        // 1. CustomerMarketingConsentController.Confirm enforces [ValidateAntiForgeryToken] (NOT [IgnoreAntiforgeryToken])
        var confirmMethod = typeof(CustomerMarketingConsentController).GetMethod(nameof(CustomerMarketingConsentController.Confirm))!;
        confirmMethod.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), inherit: true).ShouldNotBeEmpty();
        confirmMethod.GetCustomAttributes(typeof(IgnoreAntiforgeryTokenAttribute), inherit: true).ShouldBeEmpty();

        // 2. CheckoutRecoveryUnsubscribeController.Confirm preserves [IgnoreAntiforgeryToken] for RFC 8058 List-Unsubscribe-Post
        var unsubConfirmMethod = typeof(CheckoutRecoveryUnsubscribeController).GetMethod(nameof(CheckoutRecoveryUnsubscribeController.Confirm))!;
        unsubConfirmMethod.GetCustomAttributes(typeof(IgnoreAntiforgeryTokenAttribute), inherit: true).ShouldNotBeEmpty();

        // 3. Response security headers + localized MessageKey on GET and POST
        var (customerService, _, _) = CreateCustomerService(requireDoubleOptIn: true);
        var httpContext = new DefaultHttpContext();
        var controller = new CustomerMarketingConsentController(
            customerService,
            Options.Create(new CheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<CustomerMarketingConsentController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        var getResult = await controller.Index("sample-token", CancellationToken.None);
        var getModel = getResult.ShouldBeOfType<ViewResult>().Model.ShouldBeOfType<MarketingConsentConfirmViewModel>();
        getModel.MessageKey.ShouldBe("checkout.marketingConfirmPrompt");
        httpContext.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
        httpContext.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");

        var postResult = await controller.Confirm(null, "invalid-token", CancellationToken.None);
        var postModel = postResult.ShouldBeOfType<ViewResult>().Model.ShouldBeOfType<MarketingConsentConfirmViewModel>();
        postModel.MessageKey.ShouldBe("checkout.marketingConfirmInvalid");

        // 4. Safe StoreHomeUrl falls back to "/" on host-agnostic prefix when no Umbraco content root exists (P3-01)
        var prefixContext = new DefaultHttpContext();
        prefixContext.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = "/eu";
        StoreRoutingHelper.ResolveSafeStoreHomeUrl(prefixContext, umbracoContextAccessor: null).ShouldBe("/");
    }

    [Fact]
    public async Task AbandonedCheckoutRecovery_SuppressesEmailsWhenCustomerOptedOutAfterAbandonment_AndUpdatePropagatesOptOut()
    {
        var (customerService, _, _) = CreateCustomerService(requireDoubleOptIn: false);
        var dataBuilder = _fixture.CreateDataBuilder();

        // Scenario A: Explicit UpdateAsync opt-out propagates to active/abandoned checkouts
        var c1 = dataBuilder.CreateCustomer(email: "propagate-optout@example.com");
        c1.AcceptsMarketing = true;
        c1.MarketingOptInLevel = MarketingOptInLevel.SingleOptIn;
        c1.AcceptsMarketingUpdatedAtUtc = DateTime.UtcNow.AddHours(-4);

        var ac1 = new AbandonedCheckout
        {
            CustomerId = c1.Id,
            Email = c1.Email,
            Status = AbandonedCheckoutStatus.Abandoned,
            DateCreated = DateTime.UtcNow.AddHours(-3),
            LastActivityUtc = DateTime.UtcNow.AddHours(-3),
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            AcceptsMarketing = true,
            IsUnsubscribed = false,
            CurrencyCode = "USD",
            BasketTotal = 50m,
            ItemCount = 1
        };
        _fixture.DbContext.AbandonedCheckouts.Add(ac1);

        // Scenario B: AbandonedCheckout still has IsUnsubscribed=false, but Customer opted out after checkout.DateCreated
        var c2 = dataBuilder.CreateCustomer(email: "live-suppress@example.com");
        c2.AcceptsMarketing = false;
        c2.MarketingOptInLevel = MarketingOptInLevel.Unknown;
        c2.AcceptsMarketingUpdatedAtUtc = DateTime.UtcNow.AddMinutes(-5);

        var ac2 = new AbandonedCheckout
        {
            CustomerId = c2.Id,
            Email = c2.Email,
            Status = AbandonedCheckoutStatus.Abandoned,
            DateCreated = DateTime.UtcNow.AddHours(-3),
            LastActivityUtc = DateTime.UtcNow.AddHours(-3),
            DateAbandoned = DateTime.UtcNow.AddHours(-2),
            AcceptsMarketing = true,
            IsUnsubscribed = false,
            CurrencyCode = "USD",
            BasketTotal = 75m,
            ItemCount = 1
        };
        _fixture.DbContext.AbandonedCheckouts.Add(ac2);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // UpdateAsync opt-out propagates to ac1
        var optOutResult = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = c1.Id,
            AcceptsMarketing = false,
            MarketingConsentSource = Constants.MarketingConsentSources.AccountPortal
        });
        optOutResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var updatedAc1 = await _fixture.DbContext.AbandonedCheckouts.AsNoTracking().FirstAsync(x => x.Id == ac1.Id);
        updatedAc1.IsUnsubscribed.ShouldBeTrue();
        updatedAc1.AcceptsMarketing.ShouldBeFalse();

        // SendScheduledRecoveryEmailsAsync suppresses ac2 based on live Customer opt-out
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var notificationMock = new Mock<IMerchelloNotificationPublisher>();
        var abandonedService = new AbandonedCheckoutService(
            scopeProvider,
            notificationMock.Object,
            Options.Create(new AbandonedCheckoutSettings
            {
                FirstEmailDelayHours = 1,
                MaxRecoveryEmails = 3,
                RequireMarketingConsent = false
            }),
            Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings { WebsiteUrl = "https://shop.example.com" }
            }),
            NullLogger<AbandonedCheckoutService>.Instance,
            dataProtectionProvider: new EphemeralDataProtectionProvider());

        await abandonedService.SendScheduledRecoveryEmailsAsync();

        notificationMock.Verify(
            x => x.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void EmailStarterCopyProvider_ProvidesDedicatedCustomerMarketingConfirmationCopy()
    {
        var starterCopy = EmailStarterCopyProvider.GetStarterCopy(Constants.EmailTopics.CustomerMarketingConfirmation);
        starterCopy.ShouldNotBeNull();
        starterCopy.CtaUrlExpression.ShouldBe("{{confirmationUrl}}");
        starterCopy.IncludeOrderSummary.ShouldBeFalse();
        starterCopy.HeadingExpression.ShouldNotBeNullOrWhiteSpace();
    }
}
