using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Subscriptions.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// An order can belong to a customer record with a look-alike address. Its buyer is somebody else, so everything about
/// the subscription goes to the address on that order.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionBuyerTests : IClassFixture<ServiceTestFixture>
{
    private const string RecordEmail = "jo@strasse.example";
    private const string BuyerEmail = "jo@straße.example";
    private const string BuyerFirstName = "Buyer";

    // The "to" address of all 8 subscription emails in EmailStarterPresetsService
    private const string PresetTo = "{{subscription.customer.email}}";
    private readonly ServiceTestFixture _fixture;

    public SubscriptionBuyerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(BuyerEmail)]
    [InlineData(RecordEmail)] // Control
    public async Task SubscriptionEmails_GoToTheAddressOnTheOrder(string buyerEmail)
    {
        var host = new SubscriptionRenewalTestHost(_fixture);
        SubscriptionCreatedNotification? created = null;
        SubscriptionRenewedNotification? renewed = null;
        host.Notifications.Setup(n => n.PublishAsync(It.IsAny<SubscriptionCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionCreatedNotification, CancellationToken>((n, _) => created = n);
        host.Notifications.Setup(n => n.PublishAsync(It.IsAny<SubscriptionRenewedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionRenewedNotification, CancellationToken>((n, _) => renewed = n);
        var invoice = await CreateOrderAsync(host, buyerEmail);
        var payment = await host.RecordPaymentAsync(invoice);
        payment.PaymentResult = new PaymentResult
        {
            Success = true,
            VaultedMethodDetails = new VaultConfirmResult { Success = true, ProviderMethodId = "pm_order", ProviderCustomerId = "cus_order" }
        };

        await host.SetUp.SetUpForPaymentAsync(payment);
        await host.RenewAsync(await host.GetSubscriptionAsync(invoice), amount: 14m);

        string[] sentTo = [Resolve(created.ShouldNotBeNull()), Resolve(renewed.ShouldNotBeNull()), host.Created.ShouldHaveSingleItem().CustomerEmail];
        sentTo.ShouldBe([buyerEmail, buyerEmail, buyerEmail], "created email, renewed email, address given to the payment provider");
        var record = await GetRecordAsync(invoice.CustomerId);
        var isOwnRecord = buyerEmail == RecordEmail;
        var firstName = isOwnRecord ? record.FirstName : BuyerFirstName;
        new[] { created!.Subscription.Customer!.FirstName, renewed!.Subscription.Customer!.FirstName }.ShouldBe([firstName, firstName]);
        host.Created[0].CustomerName.ShouldBe(isOwnRecord ? $"{record.FirstName} {record.LastName}" : $"{BuyerFirstName} Doe");
        created.Subscription.Customer.Id.ShouldBe(record.Id);
        record.Email.ShouldBe(RecordEmail, "the record itself does not change");
    }

    /// <summary>A member who never ordered has no customer record and no saved card. Nothing may change for them.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstSubscriptionOfANormalMember_StartsAndRenews(bool hasLinkedCustomer)
    {
        var host = new SubscriptionRenewalTestHost(_fixture);
        var invoice = await host.CreateOrderAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync(c => c.Id == invoice.CustomerId)).MemberKey = hasLinkedCustomer ? Guid.NewGuid() : null;
            await db.SaveChangesAsync();
        }

        var cards = new Mock<ISavedPaymentMethodService>();
        cards.Setup(c => c.GetCustomerPaymentMethodsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var setUp = ActivatorUtilities.CreateInstance<SubscriptionSetUpService>(
            _fixture.CreateScope().ServiceProvider, host.Subscriptions, host.Quotes, cards.Object);

        await setUp.SetUpForPaymentAsync(await host.RecordPaymentAsync(invoice));

        host.Created.Count.ShouldBe(1);
        var renewal = await host.RenewAsync(await host.GetSubscriptionAsync(invoice), amount: 14m);
        renewal.ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.PlacedWithoutAccount);
    }

    /// <summary>An old or imported subscription may have no order at all. Its emails still go to the customer.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubscriptionWithoutAReadableFirstOrder_KeepsItsEmails(bool isLinkGone)
    {
        var host = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await host.SubscribeAsync(await host.CreateOrderAsync());
        await using (var db = _fixture.CreateDbContext())
        {
            if (isLinkGone)
            {
                await db.SubscriptionInvoices.ExecuteDeleteAsync();
            }
            else
            {
                await db.Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.IsDeleted, true));
            }
        }

        SubscriptionPausedNotification? paused = null;
        host.Notifications.Setup(n => n.PublishAsync(It.IsAny<SubscriptionPausedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionPausedNotification, CancellationToken>((n, _) => paused = n);

        (await host.Subscriptions.PauseAsync(subscription.Id)).Success.ShouldBeTrue();

        var record = await GetRecordAsync(subscription.CustomerId);
        paused.ShouldNotBeNull().Subscription.Customer.ShouldNotBeNull().Email.ShouldBe(record.Email);
    }

    private async Task<Invoice> CreateOrderAsync(SubscriptionRenewalTestHost host, string buyerEmail)
    {
        var invoice = await host.CreateOrderAsync();
        await using var db = _fixture.CreateDbContext();
        var customer = await db.Customers.SingleAsync(c => c.Id == invoice.CustomerId);
        customer.Email = RecordEmail;
        customer.MemberKey = Guid.NewGuid();
        customer.FirstName = "Holder";
        customer.LastName = "Record";
        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        tracked.BillingAddress.Email = buyerEmail;
        tracked.BillingAddress.Name = $"{BuyerFirstName} Doe";
        if (buyerEmail != RecordEmail)
        {
            // As OrderPlacedWithoutAccount.MarkIfNeeded leaves it
            tracked.ExtendedData = new Dictionary<string, object>(tracked.ExtendedData)
            {
                [Constants.ExtendedDataKeys.PlacedWithoutAccount] = true,
                [Constants.ExtendedDataKeys.PlacedWithOtherAddress] = true
            };
        }

        await db.SaveChangesAsync();
        return invoice;
    }

    private async Task<Customer> GetRecordAsync(Guid customerId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Customers.AsNoTracking().SingleAsync(c => c.Id == customerId);
    }

    private string Resolve<T>(T notification) where T : MerchelloNotification =>
        _fixture.GetService<IEmailTokenResolver>().ResolveTokens(PresetTo, new EmailModel<T>
        {
            Notification = notification,
            Store = new EmailStoreContext { Name = "Shop" },
            Configuration = new EmailConfiguration()
        });
}
