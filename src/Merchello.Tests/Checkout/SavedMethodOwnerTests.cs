using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Whoever types the address of a customer orders for that customer. What the gateway keeps for the customer is for the
/// account holder only. A subscription of anybody else gets a record of its own at the gateway.
/// </summary>
[Collection("Integration Tests")]
public class SavedMethodOwnerTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string AccountEmail = "account@example.com";
    private const string OrderCard = "pm_order";

    /// <summary>The places where a payment session is opened or changed.</summary>
    public enum Entry { PaymentForm, SessionForInvoice, SaveTickBox, Widget }

    public enum Buyer { AccountHolder, OtherMember, Guest }

    /// <summary>Whose record the gateway uses.</summary>
    public enum Owner { Nobody, Account, Order }

    public static TheoryData<Entry, Buyer, bool, bool, Owner> Sessions()
    {
        var data = new TheoryData<Entry, Buyer, bool, bool, Owner>();
        foreach (var entry in Enum.GetValues<Entry>())
        {
            data.Add(entry, Buyer.AccountHolder, false, true, Owner.Account);
            data.Add(entry, Buyer.OtherMember, false, false, Owner.Nobody);
            data.Add(entry, Buyer.Guest, false, false, Owner.Nobody);
            data.Add(entry, Buyer.AccountHolder, true, true, Owner.Account);
            data.Add(entry, Buyer.OtherMember, true, true, Owner.Order);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task TheGatewayGetsTheCustomer_OnlyWhenTheAccountHolderIsSignedIn(
        Entry entry, Buyer buyer, bool isSubscription, bool isSaved, Owner owner)
    {
        var shop = await StartAsync(buyer, isSubscription);

        var (savePaymentMethod, customerId) = await shop.OpenAsync(entry, asksToSave: !isSubscription);

        var invoice = await shop.LoadInvoiceAsync();
        invoice.CustomerId.ShouldBe(shop.Account.Id, "the order belongs to the customer with this address");
        savePaymentMethod.ShouldBe(isSaved);
        customerId.ShouldBe(owner switch
        {
            Owner.Account => shop.Account.Id,
            Owner.Order => invoice.Id,
            _ => null
        });
    }

    /// <summary>A gateway that cannot save a method must not stop the sale, but a subscription needs it for its renewals.</summary>
    [Theory]
    [InlineData(Entry.PaymentForm, false)]
    [InlineData(Entry.SessionForInvoice, false)]
    [InlineData(Entry.Widget, false)]
    [InlineData(Entry.PaymentForm, true)]
    [InlineData(Entry.SessionForInvoice, true)]
    [InlineData(Entry.Widget, true)]
    public async Task TheGatewayMayGoOnWithoutSaving_ExceptForASubscription(Entry entry, bool isSubscription)
    {
        var shop = await StartAsync(Buyer.AccountHolder, isSubscription);

        await shop.OpenAsync(entry, asksToSave: true);

        shop.Session.ShouldNotBeNull().SavePaymentMethod.ShouldBeTrue();
        shop.Session.IsSavingOptional.ShouldBe(!isSubscription);
    }

    [Theory]
    [InlineData(Entry.PaymentForm, Buyer.AccountHolder)]
    [InlineData(Entry.PaymentForm, Buyer.OtherMember)]
    [InlineData(Entry.Widget, Buyer.AccountHolder)]
    [InlineData(Entry.Widget, Buyer.OtherMember)]
    public async Task ASubscriptionPaidOnThePage_KeepsItsCard_ButOnlyTheAccountHolderSavesIt(Entry entry, Buyer buyer)
    {
        var shop = await StartAsync(buyer, isSubscription: true);
        ProcessPaymentRequest? sent = null;
        shop.Gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback((ProcessPaymentRequest request, CancellationToken _) => sent = request)
            .ReturnsAsync(() => new PaymentResult
            {
                Success = true,
                Status = PaymentResultStatus.Completed,
                TransactionId = "pi_1",
                Amount = 100m,
                VaultedMethodDetails = new VaultConfirmResult { Success = true, ProviderMethodId = OrderCard, ProviderCustomerId = "cus_order" }
            });
        await shop.OpenAsync(entry);
        var invoice = await shop.LoadInvoiceAsync();

        if (entry == Entry.Widget)
        {
            var captured = (await shop.Checkout.CaptureWidgetOrderAsync("stripe", new CaptureWidgetOrderDto
            {
                OrderId = "pi_1", InvoiceId = invoice.Id, MethodAlias = "cards", AcceptedTerms = true, AcceptedRecurringBilling = true
            })).Payload.ShouldBeOfType<CaptureWidgetOrderResultDto>();
            captured.Success.ShouldBeTrue(captured.ErrorMessage);
        }
        else
        {
            var paid = (await shop.Checkout.ProcessPaymentAsync(new ProcessPaymentDto
            {
                InvoiceId = invoice.Id,
                ProviderAlias = "stripe",
                MethodAlias = "cards",
                PaymentMethodToken = "pi_1",
                AcceptedTerms = true,
                AcceptedRecurringBilling = true
            })).Payload.ShouldBeOfType<ProcessPaymentResultDto>();
            paid.Success.ShouldBeTrue(paid.ErrorMessage);
        }

        sent.ShouldNotBeNull().CustomerId.ShouldBe(buyer == Buyer.AccountHolder ? shop.Account.Id : invoice.Id);
        sent.SavePaymentMethod.ShouldBeTrue();
        shop.CardsForSubscriptions().ShouldBe([OrderCard]);
        shop.Saved.ShouldBe(buyer == Buyer.AccountHolder ? [shop.Account.Id] : []);
    }

    [Theory]
    [InlineData(Buyer.AccountHolder, null, true)]
    [InlineData(Buyer.AccountHolder, "customer", true)]
    [InlineData(Buyer.OtherMember, "order", false)]
    [InlineData(Buyer.OtherMember, null, false)] // Approved before the update
    [InlineData(Buyer.OtherMember, "customer", false)] // Changed by hand
    public async Task PayPalOfAFreeTrial_IsSavedForTheAccountHolderOnly_AndPaysTheRenewals(Buyer buyer, string? keptFor, bool isSaved)
    {
        var shop = await StartAsync(buyer, isSubscription: true, price: 0m);
        var invoice = await shop.CreateInvoiceAsync();
        (await fixture.GetService<ICustomerOrderVisibilityService>().IsHiddenAsync(invoice)).ShouldBe(!isSaved);
        shop.Gateway.SetupGet(p => p.Metadata).Returns(Metadata("paypal"));
        VaultConfirmRequest? confirmed = null;
        shop.Gateway
            .Setup(p => p.ConfirmVaultSetupAsync(It.IsAny<VaultConfirmRequest>(), It.IsAny<CancellationToken>()))
            .Callback((VaultConfirmRequest request, CancellationToken _) => confirmed = request)
            .ReturnsAsync(new VaultConfirmResult { Success = true, ProviderMethodId = "tok", ProviderCustomerId = "pp_order", DisplayLabel = "PayPal" });
        shop.Use("paypal");
        fixture.MockHttpContext.HttpContext!.Request.QueryString = new QueryString(
            $"?invoiceId={invoice.Id}&provider=paypal&vaultSetup=true&approval_token_id=setup-1{(keptFor == null ? "" : $"&keptFor={keptFor}")}");

        var returned = await shop.Checkout.HandleReturnAsync(new PaymentReturnQueryDto { InvoiceId = invoice.Id, Provider = "paypal" });

        returned.Success.ShouldBeTrue(returned.Message);
        shop.CardsForSubscriptions().ShouldBe(["tok"]);
        shop.Saved.ShouldBe(isSaved ? [shop.Account.Id] : []);
        shop.Subscriptions.Verify(
            s => s.LinkSavedPaymentMethodForInvoiceAsync(invoice.Id, It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            isSaved ? Times.Once() : Times.Never());
        if (!isSaved)
        {
            // PayPal compares it with the owner that the set-up was made for
            confirmed.ShouldNotBeNull().CustomerId.ShouldBe(keptFor == "order" ? invoice.Id : shop.Account.Id);
        }
    }

    [Theory]
    [InlineData("stripe", Buyer.AccountHolder)]
    [InlineData("stripe", Buyer.OtherMember)]
    [InlineData("paypal", Buyer.OtherMember)]
    public async Task ATrialThatTheAccountShows_IsStillNotPaidWithSomebodyElsesMethodInTheAccount(string alias, Buyer buyer)
    {
        // The account holder has confirmed the address, so the account shows every order with it
        var visibility = new Mock<ICustomerOrderVisibilityService>();
        var shop = await StartAsync(buyer, isSubscription: true, price: 0m, visibility.Object);
        var invoice = await shop.CreateInvoiceAsync();
        shop.Gateway.SetupGet(p => p.Metadata).Returns(Metadata(alias));
        shop.Use(alias);
        var method = new VaultConfirmResult
        {
            Success = true, ProviderMethodId = "tok", ProviderCustomerId = "cus_order", IsForOrderOnly = buyer != Buyer.AccountHolder
        };
        shop.Gateway
            .Setup(p => p.ConfirmVaultSetupAsync(It.Is<VaultConfirmRequest>(r => r.CustomerId == invoice.Id), It.IsAny<CancellationToken>()))
            .ReturnsAsync(method);
        shop.Gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentResult
            {
                Success = true, Status = PaymentResultStatus.Completed, TransactionId = "seti_1", Amount = 0m, VaultedMethodDetails = method
            });
        fixture.MockHttpContext.HttpContext!.Request.QueryString = new QueryString(alias == "stripe"
            ? $"?invoiceId={invoice.Id}&provider=stripe&setup_intent=seti_1"
            : $"?invoiceId={invoice.Id}&provider=paypal&vaultSetup=true&approval_token_id=setup-1&keptFor=order");

        var returned = await shop.Checkout.HandleReturnAsync(new PaymentReturnQueryDto { InvoiceId = invoice.Id, Provider = alias });

        returned.Success.ShouldBeTrue(returned.Message);
        shop.CardsForSubscriptions().ShouldBe(["tok"]);
        shop.Saved.ShouldBe(buyer == Buyer.AccountHolder ? [shop.Account.Id] : []);
    }

    private static PaymentProviderMetadata Metadata(string alias) =>
        new() { Alias = alias, DisplayName = alias, SupportsVaultedPayments = true };

    private async Task<Shop> StartAsync(Buyer buyer, bool isSubscription, decimal price = 100m, ICustomerOrderVisibilityService? visibility = null)
    {
        var memberKey = Guid.NewGuid();
        var members = new Mock<IMemberManager>();
        if (buyer != Buyer.Guest)
        {
            var email = buyer == Buyer.AccountHolder ? AccountEmail : "other@example.com";
            var user = MemberIdentityUser.CreateNew(email, email, "Member", isApproved: true, name: "A");
            user.Key = buyer == Buyer.AccountHolder ? memberKey : Guid.NewGuid();
            members.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(user);
            members.Setup(m => m.IsLoggedIn()).Returns(true);
        }

        var shopper = new CheckoutPaymentTestDriver(fixture, members: members.Object);
        var builder = fixture.CreateDataBuilder();
        var account = builder.CreateCustomer(AccountEmail);
        account.MemberKey = memberKey;
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Coffee", builder.CreateTaxGroup("Tax", 0m));
        if (isSubscription)
        {
            root.IsSubscriptionProduct = true;
            root.SubscriptionBillingInterval = BillingInterval.Monthly;
            root.SubscriptionBillingIntervalCount = 1;
        }

        var product = builder.CreateProduct("Coffee", root, price);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
        await builder.SaveChangesAsync();
        await shopper.StartCheckoutAsync(product);
        await shopper.SaveAddressAsync(email: AccountEmail);
        if (buyer == Buyer.AccountHolder)
        {
            // As the shop does when a member signs in
            await fixture.DbContext.Baskets.ExecuteUpdateAsync(s => s.SetProperty(b => b.CustomerId, account.Id));
        }

        return new Shop(fixture, shopper, members.Object, account, visibility ?? fixture.GetService<ICustomerOrderVisibilityService>());
    }

    private sealed class Shop
    {
        private readonly ServiceTestFixture _fixture;
        private readonly CheckoutPaymentTestDriver _shopper;
        private readonly RecordingNotificationPublisher _notifications;
        private readonly CheckoutExpressPaymentService _express;
        private PaymentRequest? _session;
        private PaymentSessionVaultUpdateRequest? _update;

        public Shop(
            ServiceTestFixture fixture,
            CheckoutPaymentTestDriver shopper,
            IMemberManager members,
            Customer account,
            ICustomerOrderVisibilityService visibility)
        {
            _fixture = fixture;
            _shopper = shopper;
            Account = account;
            Gateway.As<ISubscriptionPaymentProvider>();
            Gateway.As<IPaymentSessionVaultUpdateProvider>()
                .Setup(p => p.UpdatePaymentSessionVaultAsync(It.IsAny<PaymentSessionVaultUpdateRequest>(), It.IsAny<CancellationToken>()))
                .Callback((PaymentSessionVaultUpdateRequest request, CancellationToken _) => _update = request)
                .ReturnsAsync(PaymentSessionVaultUpdateResult.Succeeded());
            Gateway.SetupGet(p => p.Metadata).Returns(Metadata("stripe"));
            Gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
            [
                new PaymentMethodDefinition { Alias = "cards", DisplayName = "Card", IntegrationType = PaymentIntegrationType.HostedFields }
            ]);
            Gateway
                .Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
                .Callback((PaymentRequest request, CancellationToken _) => _session = request)
                .ReturnsAsync(PaymentSessionResult.HostedFields("stripe", "cards", "/a.js", "/s.js", sdkConfig: [], sessionId: "pi_1"));
            Use("stripe");

            var savedMethods = new Mock<ISavedPaymentMethodService>();
            savedMethods
                .Setup(s => s.ConfirmSetupAsync(It.IsAny<ConfirmVaultSetupParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ConfirmVaultSetupParameters p, CancellationToken _) => Save(p.CustomerId, "tok"));
            savedMethods
                .Setup(s => s.SaveFromCheckoutAsync(It.IsAny<SavePaymentMethodFromCheckoutParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SavePaymentMethodFromCheckoutParameters p, CancellationToken _) => Save(p.CustomerId, p.ProviderMethodId));

            _notifications = new RecordingNotificationPublisher(fixture.GetService<IMerchelloNotificationPublisher>());
            var payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.ServiceProvider, _notifications);
            var guard = new CheckoutPaymentGuardService(
                payments, fixture.GetService<ICheckoutService>(), shopper.Sessions, fixture.GetService<ICustomerService>(),
                Mock.Of<IPostPurchaseUpsellService>(), Mock.Of<IMediaService>(), new MediaUrlGeneratorCollection(() => []), members,
                fixture.MockHttpContext, NullLogger<CheckoutPaymentGuardService>.Instance, orderVisibilityService: visibility);
            _express = new CheckoutExpressPaymentService(
                fixture.PaymentProviderManagerMock.Object, payments, savedMethods.Object, shopper.Invoices,
                fixture.GetService<ICheckoutService>(), shopper.Sessions, fixture.GetService<IBasketCalculationService>(),
                fixture.GetService<ICustomerService>(), fixture.GetService<IStorefrontContextService>(), fixture.GetService<ICurrencyService>(),
                fixture.GetService<IExchangeRateCache>(), members, fixture.GetService<AddressFactory>(), fixture.GetService<BasketFactory>(),
                fixture.GetService<LineItemFactory>(), guard, Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
                fixture.MockHttpContext, NullLogger<CheckoutExpressPaymentService>.Instance);
            Checkout = new CheckoutPaymentsOrchestrationService(
                fixture.PaymentProviderManagerMock.Object, payments, savedMethods.Object, shopper.Invoices, fixture.GetService<ICheckoutService>(),
                shopper.Sessions, fixture.GetService<ICustomerService>(), fixture.GetService<IStorefrontContextService>(),
                Mock.Of<IMerchelloNotificationPublisher>(), members, fixture.MockHttpContext, guard, _express, shopper.Saved.Object,
                NullLogger<CheckoutPaymentsOrchestrationService>.Instance, currencyService: fixture.GetService<ICurrencyService>(),
                subscriptionService: Subscriptions.Object, orderVisibilityService: visibility);
        }

        public Mock<IPaymentProvider> Gateway { get; } = new();

        public Mock<ISubscriptionService> Subscriptions { get; } = new();

        public CheckoutPaymentsOrchestrationService Checkout { get; }

        public Customer Account { get; }

        /// <summary>The customers that a payment method was saved for.</summary>
        public List<Guid> Saved { get; } = [];

        public void Use(string alias) => _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                Gateway.Object,
                new PaymentProviderSetting { ProviderAlias = alias, DisplayName = alias, IsEnabled = true, IsVaultingEnabled = true }));

        public PaymentRequest? Session => _session;

        /// <returns>What the gateway is told.</returns>
        public async Task<(bool SavePaymentMethod, Guid? CustomerId)> OpenAsync(Entry entry, bool asksToSave = false)
        {
            if (entry == Entry.Widget)
            {
                var order = (await _express.CreateWidgetOrderAsync("stripe", new CreateWidgetOrderDto
                {
                    MethodAlias = "cards", SavePaymentMethod = asksToSave, AcceptedTerms = true, AcceptedRecurringBilling = true
                })).Payload.ShouldBeOfType<CreateWidgetOrderResultDto>();
                order.Success.ShouldBeTrue(order.ErrorMessage);
                return (_session!.SavePaymentMethod, _session.CustomerId);
            }

            var request = new InitiatePaymentDto
            {
                ProviderAlias = "stripe",
                MethodAlias = "cards",
                ReturnUrl = "/checkout/return",
                CancelUrl = "/checkout/cancel",
                SavePaymentMethod = asksToSave && entry == Entry.PaymentForm
            };
            var opened = (await Checkout.InitiatePaymentAsync(request)).Payload.ShouldBeOfType<PaymentSessionResultDto>();
            opened.Success.ShouldBeTrue(opened.ErrorMessage);
            _fixture.DbContext.ChangeTracker.Clear();
            if (entry == Entry.PaymentForm)
            {
                return (_session!.SavePaymentMethod, _session.CustomerId);
            }

            if (entry == Entry.SaveTickBox)
            {
                var updated = (await Checkout.UpdatePaymentSessionVaultAsync(new UpdatePaymentSessionVaultDto
                {
                    ProviderAlias = "stripe", MethodAlias = "cards", SessionId = "pi_1", SavePaymentMethod = asksToSave
                })).Payload.ShouldBeOfType<UpdatePaymentSessionVaultResultDto>();
                updated.Success.ShouldBeTrue(updated.ErrorMessage);
                updated.SavePaymentMethod.ShouldBe(_update!.SavePaymentMethod);
                return (_update.SavePaymentMethod, _update.CustomerId);
            }

            _session = null;
            request.SavePaymentMethod = asksToSave;
            var result = await Checkout.CreatePaymentSessionAsync(opened.InvoiceId!.Value, request);
            _session.ShouldNotBeNull(result.Payload?.ToString());
            return (_session.SavePaymentMethod, _session.CustomerId);
        }

        public async Task<Invoice> CreateInvoiceAsync()
        {
            var basket = await _fixture.DbContext.Baskets.AsNoTracking().SingleAsync();
            var created = await _shopper.Invoices.CreateOrderFromBasketAsync(basket, await _shopper.Sessions.GetSessionAsync(basket.Id));
            created.Success.ShouldBeTrue(created.Messages.FirstOrDefault()?.Message);
            _fixture.DbContext.ChangeTracker.Clear();
            return await LoadInvoiceAsync();
        }

        public Task<Invoice> LoadInvoiceAsync() => _shopper.LoadAsync(_fixture.DbContext.Invoices.AsNoTracking().Single().Id);

        /// <summary>The cards that came with the payments, which is what a new subscription is paid with.</summary>
        public IEnumerable<string?> CardsForSubscriptions() => _notifications.Published
            .OfType<PaymentCreatedNotification>()
            .Select(n => n.Payment.PaymentResult?.VaultedMethodDetails?.ProviderMethodId);

        private CrudResult<SavedPaymentMethod> Save(Guid customerId, string providerMethodId)
        {
            Saved.Add(customerId);
            return new CrudResult<SavedPaymentMethod>
            {
                ResultObject = new SavedPaymentMethod
                {
                    CustomerId = customerId, ProviderAlias = "stripe", ProviderMethodId = providerMethodId, DisplayLabel = "Saved"
                }
            };
        }
    }
}
