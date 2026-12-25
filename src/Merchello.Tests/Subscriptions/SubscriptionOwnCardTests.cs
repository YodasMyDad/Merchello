using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// Whoever types an address at checkout orders for the customer with that address. The renewals are paid with a card of the
/// account only when the account holder placed the order.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionOwnCardTests : IClassFixture<ServiceTestFixture>
{
    private const string AccountCard = "pm_account";
    private const string OrderCard = "pm_order";
    private readonly ServiceTestFixture _fixture;

    public SubscriptionOwnCardTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true, true, false)] // Somebody else typed the address of an account
    [InlineData(false, false, false)] // Somebody else typed the address of an earlier guest
    [InlineData(true, false, true)] // Control: the account holder was signed in
    public async Task RenewalsUseASavedCard_OnlyWhenTheAccountHolderOrdered(bool hasAccount, bool isPlacedWithoutAccount, bool usesAccountCard)
    {
        var (host, invoice, setUp) = await CreateAsync(hasAccount, isPlacedWithoutAccount);

        await setUp.SetUpForPaymentAsync(await host.RecordPaymentAsync(invoice));

        host.Created.Select(c => c.ProviderPaymentMethodId).ShouldBe(usesAccountCard ? [AccountCard] : []);
        if (!usesAccountCard)
        {
            (await setUp.GetOutstandingAsync(invoice.Id))!.Lines.ShouldHaveSingleItem().Status.ShouldBe(SubscriptionSetUpStatus.Failed);
            (await host.LoadInvoiceAsync(invoice.Id)).Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("was not signed in"));
        }
    }

    [Fact]
    public async Task ACardAddedToTheAccountLater_IsNotUsedByARetry()
    {
        var (host, invoice, setUp) = await CreateAsync(hasAccount: true, isPlacedWithoutAccount: true);
        await setUp.SetUpForPaymentAsync(await host.RecordPaymentAsync(invoice));
        var line = (await setUp.GetOutstandingAsync(invoice.Id))!.Lines.Single();

        var retried = await setUp.SetUpLineAsync(new() { InvoiceId = invoice.Id, LineItemId = line.LineItemId, HasCheckedProvider = true });

        retried.Success.ShouldBeFalse();
        host.Created.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheCardOfTheOrdersOwnPayment_IsUsed()
    {
        var (host, invoice, setUp) = await CreateAsync(hasAccount: true, isPlacedWithoutAccount: true);
        var payment = await host.RecordPaymentAsync(invoice);
        payment.PaymentResult = new PaymentResult
        {
            Success = true,
            VaultedMethodDetails = new VaultConfirmResult { Success = true, ProviderMethodId = OrderCard, ProviderCustomerId = "cus_order" }
        };

        await setUp.SetUpForPaymentAsync(payment);

        var created = host.Created.ShouldHaveSingleItem();
        created.ProviderPaymentMethodId.ShouldBe(OrderCard);
        created.ProviderCustomerId.ShouldBe("cus_order");
        (await host.GetSubscriptionAsync(invoice)).SavedPaymentMethodId.ShouldBeNull();
    }

    [Fact]
    public async Task TheCardOfAnAuthorizedPayment_IsUsed_WhenStaffCaptureItLater()
    {
        var (host, invoice, setUp) = await CreateAsync(hasAccount: true, isPlacedWithoutAccount: true);
        var payment = await host.RecordPaymentAsync(invoice);
        payment.CaptureStatus = PaymentCaptureStatus.Authorized;
        payment.PaymentResult = new PaymentResult
        {
            Success = true,
            VaultedMethodDetails = new VaultConfirmResult { Success = true, ProviderMethodId = OrderCard, ProviderCustomerId = "cus_order" }
        };
        await setUp.SetUpForPaymentAsync(payment);
        host.Created.ShouldBeEmpty();

        // The capture says nothing about the card
        payment.CaptureStatus = PaymentCaptureStatus.Captured;
        payment.PaymentResult = null;
        await setUp.SetUpForPaymentAsync(payment);

        var created = host.Created.ShouldHaveSingleItem();
        created.ProviderPaymentMethodId.ShouldBe(OrderCard);
        created.ProviderCustomerId.ShouldBe("cus_order");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_IsHiddenLikeTheFirstOrder_AndGetsNoExemptionOfTheAccount(bool isPlacedWithoutAccount)
    {
        var (host, invoice, _) = await CreateAsync(hasAccount: true, isPlacedWithoutAccount: false);
        var subscription = await host.SubscribeAsync(invoice);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync(c => c.Id == invoice.CustomerId)).TaxExempt = true;
            await MarkAsync(db, invoice.Id, isPlacedWithoutAccount);
            await db.SaveChangesAsync();
        }

        var renewal = await host.RenewAsync(subscription, amount: 14m);

        renewal.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PlacedWithoutAccount).ShouldBe(isPlacedWithoutAccount);
        renewal.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.IsTaxExempt).ShouldBe(!isPlacedWithoutAccount);
    }

    [Theory]
    [InlineData("cus_account", true)]
    [InlineData("cus_order", false)] // Bought before the shop linked the member to the customer
    public async Task ACardSavedInTheAccount_ReplacesTheCard_OnlyWithTheSameRecordAtTheProvider(string recordOfTheOrder, bool isReplaced)
    {
        var (host, invoice, setUp) = await CreateAsync(hasAccount: true, isPlacedWithoutAccount: true);
        var payment = await host.RecordPaymentAsync(invoice);
        payment.PaymentResult = new PaymentResult
        {
            Success = true,
            VaultedMethodDetails = new VaultConfirmResult { Success = true, ProviderMethodId = OrderCard, ProviderCustomerId = recordOfTheOrder }
        };
        await setUp.SetUpForPaymentAsync(payment);
        var subscription = await host.GetSubscriptionAsync(invoice);
        var card = new SavedPaymentMethod
        {
            CustomerId = invoice.CustomerId,
            ProviderAlias = SubscriptionRenewalTestHost.ProviderAlias,
            ProviderCustomerId = "cus_account",
            ProviderMethodId = AccountCard
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.SavedPaymentMethods.Add(card);
            await db.SaveChangesAsync();
        }

        var result = await host.Subscriptions.UpdatePaymentMethodAsync(subscription.Id, card.Id);

        result.Success.ShouldBe(isReplaced, string.Join("; ", result.Messages.Select(m => m.Message)));
        (await host.GetSubscriptionAsync(invoice)).SavedPaymentMethodId.ShouldBe(isReplaced ? card.Id : null);
        if (!isReplaced)
        {
            result.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain("cancel the subscription and start a new one");
        }
    }

    private static async Task MarkAsync(MerchelloDbContext db, Guid invoiceId, bool isPlacedWithoutAccount)
    {
        if (!isPlacedWithoutAccount)
        {
            return;
        }

        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        tracked.ExtendedData = new Dictionary<string, object>(tracked.ExtendedData) { [Constants.ExtendedDataKeys.PlacedWithoutAccount] = true };
    }

    private async Task<(SubscriptionRenewalTestHost Host, Invoice Invoice, SubscriptionSetUpService SetUp)> CreateAsync(
        bool hasAccount,
        bool isPlacedWithoutAccount)
    {
        var host = new SubscriptionRenewalTestHost(_fixture);
        var invoice = await host.CreateOrderAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync(c => c.Id == invoice.CustomerId)).MemberKey = hasAccount ? Guid.NewGuid() : null;
            await MarkAsync(db, invoice.Id, isPlacedWithoutAccount);
            await db.SaveChangesAsync();
        }

        var cards = new Mock<ISavedPaymentMethodService>();
        cards.Setup(c => c.GetCustomerPaymentMethodsAsync(invoice.CustomerId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        [
            new SavedPaymentMethod
            {
                CustomerId = invoice.CustomerId,
                ProviderAlias = SubscriptionRenewalTestHost.ProviderAlias,
                ProviderCustomerId = "cus_account",
                ProviderMethodId = AccountCard,
                IsDefault = true,
                DateCreated = DateTime.UtcNow
            }
        ]);
        var setUp = ActivatorUtilities.CreateInstance<SubscriptionSetUpService>(
            _fixture.CreateScope().ServiceProvider, host.Subscriptions, host.Quotes, cards.Object);
        return (host, invoice, setUp);
    }
}
