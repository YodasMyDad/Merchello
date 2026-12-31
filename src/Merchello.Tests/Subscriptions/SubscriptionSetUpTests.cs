using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A subscription that was paid but not made is seen by staff, and they can start it without a second charge.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionSetUpTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly SubscriptionRenewalTestHost _site;

    public SubscriptionSetUpTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _site = new SubscriptionRenewalTestHost(fixture);
    }

    // The payment notification and a member of staff
    [Fact]
    public async Task TwoSetUpsAtOnce_MakeOneSubscription()
    {
        var invoice = await _site.CreateOrderAsync();
        var payment = await _site.RecordPaymentAsync(invoice);
        var lineId = invoice.Orders!.Single().LineItems!.Single().Id;

        await Task.WhenAll(
            Task.Run(() => _site.SetUp.SetUpForPaymentAsync(payment)),
            Task.Run(() => _site.SetUp.SetUpLineAsync(new SetUpSubscriptionParameters
            {
                InvoiceId = invoice.Id,
                LineItemId = lineId,
                HasCheckedProvider = true
            })));

        _site.Created.Count.ShouldBe(1);
        (await _site.GetAllSubscriptionsAsync()).Count.ShouldBe(1);
    }

    // Two servers handle the same payment. Both find no subscription and ask the provider, which knows the request by its
    // key: it answers both with the same subscription, or refuses the second one while the first is still busy.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondServer_LeavesOneSubscription_AndNoNoteThatItIsNotKnown(bool isSameAnswer)
    {
        var first = new SubscriptionRenewalTestHost(_fixture) { OnCreate = _ => ProviderSubscriptionResult.Succeeded("sub_same", SubscriptionStatus.Active) };
        var invoice = await _site.CreateOrderAsync();
        var line = invoice.Orders!.Single().LineItems!.Single();
        var payment = await _site.RecordPaymentAsync(invoice);
        _site.OnCreate = _ =>
        {
            // The first server finishes while the second one waits for its answer
            first.Subscriptions.CreateSubscriptionAsync(new CreateSubscriptionParameters
            {
                CustomerId = invoice.CustomerId,
                ProductId = line.ProductId!.Value,
                PlanName = "Coffee",
                PaymentProviderAlias = SubscriptionRenewalTestHost.ProviderAlias,
                CurrencyCode = "GBP",
                UnitAmount = 10m,
                InitialInvoiceId = invoice.Id,
                InitialLineItemId = line.Id
            }).GetAwaiter().GetResult().Success.ShouldBeTrue();
            return isSameAnswer
                ? ProviderSubscriptionResult.Succeeded("sub_same", SubscriptionStatus.Active)
                : ProviderSubscriptionResult.Unknown("Another request with this key is still in progress.");
        };

        await _site.SetUp.SetUpForPaymentAsync(payment);

        (await _site.GetAllSubscriptionsAsync()).ShouldHaveSingleItem().ProviderSubscriptionId.ShouldBe("sub_same");
        (await _site.SetUp.GetOutstandingAsync(invoice.Id))!.Lines.ShouldBeEmpty();
        (await GetNotesAsync(invoice)).ShouldNotContain(n => n.Contains("not known"));
    }

    // The same answer for another order line is not this line's subscription
    [Fact]
    public async Task AnIdThatBelongsToAnotherLine_IsNotTakenForThisOne()
    {
        _site.OnCreate = _ => ProviderSubscriptionResult.Succeeded("sub_same", SubscriptionStatus.Active);
        var invoice = await _site.CreateOrderAsync();
        await _site.SubscribeAsync(invoice);
        var line = invoice.Orders!.Single().LineItems!.Single();

        var other = await _site.Subscriptions.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = invoice.CustomerId,
            ProductId = line.ProductId!.Value,
            PlanName = "Coffee",
            PaymentProviderAlias = SubscriptionRenewalTestHost.ProviderAlias,
            CurrencyCode = "GBP",
            UnitAmount = 10m,
            InitialLineItemId = Guid.NewGuid()
        });

        other.Success.ShouldBeFalse();
        (await _site.GetAllSubscriptionsAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARefusedSetUp_IsShownToStaff_AndStartsLaterWithoutASecondCharge()
    {
        var invoice = await _site.CreateOrderAsync();
        _site.OnCreate = _ => ProviderSubscriptionResult.Failed("The card was refused.");
        await _site.PayAsync(invoice);

        var line = await GetOnlyLineAsync(invoice);
        line.Status.ShouldBe(SubscriptionSetUpStatus.Failed);
        line.Message!.ShouldContain("The card was refused.");
        line.CanSetUp.ShouldBeTrue();
        line.RequiresProviderCheck.ShouldBeFalse();
        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("was not set up") && n.Contains("The card was refused."));

        _site.OnCreate = _ => ProviderSubscriptionResult.Succeeded("sub_1", SubscriptionStatus.Active);
        var result = await SetUpAsync(invoice, line);

        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        (await _site.SetUp.GetOutstandingAsync(invoice.Id))!.Lines.ShouldBeEmpty();
        _site.Created.Count.ShouldBe(2);
        // The provider must not repeat its first refusal, and starts charging when the paid period ends
        _site.Created[1].Attempt.ShouldBe(2);
        _site.Created[1].RenewalTotal.ShouldBe(_site.Created[0].RenewalTotal);
        _site.Created[1].FirstBillingDateUtc.ShouldBe(_site.Created[0].FirstBillingDateUtc);
        _site.Created[1].FirstBillingDateUtc!.Value.ShouldBeGreaterThan(DateTime.UtcNow.AddDays(27));
        (await CountPaymentsAsync(invoice)).ShouldBe(1);

        // Somebody else presses the button on an old page
        (await SetUpAsync(invoice, line)).Success.ShouldBeFalse();
        _site.Created.Count.ShouldBe(2);
    }

    /// <summary>
    /// The provider may have made the subscription. It is only asked again when it recognises the same request.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnclearAnswer_NeverRisksASecondSubscription(bool recognisesTheRequest)
    {
        _site.Capabilities = new SubscriptionProviderCapabilities { SupportsSubscriptions = true, SupportsSafeCreateRetry = recognisesTheRequest };
        var invoice = await _site.CreateOrderAsync();
        _site.OnCreate = _ => ProviderSubscriptionResult.Unknown("No answer.");
        var payment = await _site.PayAsync(invoice);
        var line = await GetOnlyLineAsync(invoice);
        line.Status.ShouldBe(SubscriptionSetUpStatus.Unknown);
        line.RequiresProviderCheck.ShouldBe(!recognisesTheRequest);

        // The capture notification follows the payment notification
        await _site.SetUp.SetUpForPaymentAsync(payment);
        _site.Created.Count.ShouldBe(recognisesTheRequest ? 2 : 1);

        _site.OnCreate = _ => ProviderSubscriptionResult.Succeeded("sub_1", SubscriptionStatus.Active);
        if (!recognisesTheRequest)
        {
            (await SetUpAsync(invoice, line)).Success.ShouldBeFalse();
            _site.Created.Count.ShouldBe(1);
        }

        (await SetUpAsync(invoice, line, hasCheckedProvider: !recognisesTheRequest)).Success.ShouldBeTrue();
        _site.Created[^1].Attempt.ShouldBe(1);
        _site.Created[^1].IsRetry.ShouldBeTrue();
        (await _site.GetAllSubscriptionsAsync()).Count.ShouldBe(1);
    }

    /// <summary>
    /// An order of 64: a subscription of 10, a mug of 50 and delivery of 4. Money goes back while the order is on hold.
    /// </summary>
    [Theory]
    [InlineData(5, "starts")] // Less than the subscription costs, and the mug can explain it
    [InlineData(20, "waits")] // Could be the subscription or part of the mug
    [InlineData(60, "never")] // What is left does not pay for the subscription
    [InlineData(64, "never")]
    public async Task ARefundOfAHeldOrder_IsNeverIgnored_AndNeverStartsWhatWasGivenBack(double refund, string expected)
    {
        var invoice = await _site.CreateOrderAsync(price: 10m, deliveryCost: 4m, otherProductPrice: 50m);
        var payment = await _site.RecordPaymentAsync(invoice);
        await _site.RefundAsync(payment, (decimal)refund);

        await _site.SetUp.SetUpForReleasedOrderAsync((await _site.LoadInvoiceAsync(invoice.Id)).Orders!.Single());

        _site.Created.Count.ShouldBe(expected == "starts" ? 1 : 0);
        var outstanding = (await _site.SetUp.GetOutstandingAsync(invoice.Id))!.Lines;
        if (expected != "waits")
        {
            outstanding.ShouldBeEmpty();
            var lineId = (await _site.LoadInvoiceAsync(invoice.Id)).Orders!.Single().LineItems!.Single(li => li.Name == "Coffee").Id;
            (await SetUpAsync(invoice, new SubscriptionSetUpLineDto { LineItemId = lineId }, hasCheckedProvider: true)).Success.ShouldBeFalse();
            _site.Created.Count.ShouldBe(expected == "starts" ? 1 : 0);
            return;
        }

        var line = outstanding.ShouldHaveSingleItem();
        line.Status.ShouldBe(SubscriptionSetUpStatus.Waiting);
        (await GetNotesAsync(invoice)).ShouldContain(n => n.Contains("waits for you"));
        (await SetUpAsync(invoice, line)).Success.ShouldBeTrue();
        _site.Created.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ASubscriptionSetUpWeeksLater_IsNotChargedForTheTimeItDidNotExist()
    {
        var invoice = await _site.CreateOrderAsync();
        var payment = await _site.RecordPaymentAsync(invoice);
        var paidAt = DateTime.UtcNow.AddDays(-45);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Payments.SingleAsync(p => p.Id == payment.Id)).DateCreated = paidAt;
            await db.SaveChangesAsync();
        }

        var line = await GetOnlyLineAsync(invoice);
        line.Status.ShouldBe(SubscriptionSetUpStatus.NotStarted);
        (await SetUpAsync(invoice, line, hasCheckedProvider: true)).Success.ShouldBeTrue();

        _site.Created.ShouldHaveSingleItem().FirstBillingDateUtc!.Value.ShouldBe(paidAt.AddMonths(1).AddMonths(1), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task ACancelledOrder_NeverStartsItsSubscription()
    {
        var invoice = await _site.CreateOrderAsync();
        var payment = await _site.RecordPaymentAsync(invoice);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Orders.SingleAsync(o => o.InvoiceId == invoice.Id)).Status = OrderStatus.Cancelled;
            await db.SaveChangesAsync();
        }

        await _site.SetUp.SetUpForPaymentAsync(payment);

        _site.Created.ShouldBeEmpty();
        (await _site.SetUp.GetOutstandingAsync(invoice.Id))!.Lines.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOrderPage_OnlyAnswersForItsOwnStore(bool isOwnStore)
    {
        var invoice = await _site.CreateOrderAsync();
        _site.OnCreate = _ => ProviderSubscriptionResult.Failed("No");
        await _site.PayAsync(invoice);
        var storeContext = _fixture.GetService<IStoreContext>();
        var storeId = Guid.NewGuid();
        if (isOwnStore)
        {
            await using var db = _fixture.CreateDbContext();
            (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).StoreId = storeId;
            await db.SaveChangesAsync();
        }

        using var scope = storeContext.BeginScope(storeId, "other", isDefaultStore: false, isMultiStoreActive: true);
        var controller = new SubscriptionSetUpApiController(
            _site.SetUp, _fixture.GetService<IInvoiceService>(), storeContext, Moq.Mock.Of<IBackOfficeSecurityAccessor>());

        var shown = await controller.GetSubscriptionSetUp(invoice.Id);
        var lineId = invoice.Orders!.Single().LineItems!.Single().Id;
        _site.OnCreate = _ => ProviderSubscriptionResult.Succeeded("sub_1", SubscriptionStatus.Active);
        var done = await controller.SetUpSubscription(invoice.Id, new SetUpSubscriptionDto { LineItemId = lineId });

        if (!isOwnStore)
        {
            shown.ShouldBeOfType<NotFoundResult>();
            done.ShouldBeOfType<NotFoundResult>();
            _site.Created.Count.ShouldBe(1);
            return;
        }

        shown.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<SubscriptionSetUpDto>().Lines.Count.ShouldBe(1);
        done.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<SubscriptionSetUpDto>().Lines.ShouldBeEmpty();
    }

    private async Task<SubscriptionSetUpLineDto> GetOnlyLineAsync(Invoice invoice) =>
        (await _site.SetUp.GetOutstandingAsync(invoice.Id))!.Lines.ShouldHaveSingleItem();

    private async Task<CrudResult<Subscription>> SetUpAsync(Invoice invoice, SubscriptionSetUpLineDto line, bool hasCheckedProvider = false)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var result = await _site.SetUp.SetUpLineAsync(new SetUpSubscriptionParameters
        {
            InvoiceId = invoice.Id,
            LineItemId = line.LineItemId,
            HasCheckedProvider = hasCheckedProvider,
            StaffName = "Sam"
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task<List<string>> GetNotesAsync(Invoice invoice) =>
        (await _site.LoadInvoiceAsync(invoice.Id)).Notes.Select(n => n.Description ?? string.Empty).ToList();

    private async Task<int> CountPaymentsAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Payments.CountAsync(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Payment);
    }
}
