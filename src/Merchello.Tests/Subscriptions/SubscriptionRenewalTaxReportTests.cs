using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Tests.Tax.Handlers;
using Merchello.Tests.Tax.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// The payment gateway charges a renewal without asking the tax provider. The provider gets the sale afterwards, with the
/// amounts that were paid.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionRenewalTaxReportTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly LedgerTaxProvider _provider = new();
    private ITaxProvider? _active;
    private bool _isProviderBroken;

    /// <summary>Runs when the provider has the sale and the handler is about to store a return.</summary>
    private Func<Task>? _beforeReturn;

    public SubscriptionRenewalTaxReportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _active = _provider;
        var manager = _fixture.TaxProviderManagerMock;
        manager.Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _active == null || _isProviderBroken ? null : Register(_active));
        manager.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (_beforeReturn is { } other && _provider.Net > 0m)
                {
                    _beforeReturn = null;
                    await other();
                }

                return _active == null || _isProviderBroken ? [] : [Register(_active)];
            });
        manager.Setup(m => m.HasFailedActiveProviderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _isProviderBroken);
        manager.Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

        static RegisteredTaxProvider Register(ITaxProvider provider) =>
            new(provider, new TaxProviderSetting { ProviderKey = provider.Metadata.Alias, IsEnabled = true }, configuration: null);
    }

    [Theory]
    // Prices with tax: 12.00 contains 2.00, delivery 6.00 contains 1.00
    [InlineData("taxjar", true, true, false, 12, 6, 18, 3, 5)]
    [InlineData("stripe", true, true, false, 12, 6, 18, 3, 5)]
    [InlineData("taxjar", true, true, false, 12, 0, 12, 2, 0)]
    [InlineData("taxjar", false, false, false, 10, 5, 18, 3, 5)]
    [InlineData("taxjar", false, true, false, 10, 6, 18, 3, 5)]
    [InlineData("taxjar", true, true, true, 12, 6, 15, 0, 5)]
    [InlineData("taxjar", false, false, true, 10, 5, 15, 0, 5)]
    public async Task Renewal_IsReportedWithWhatWasPaid(
        string kind, bool pricesIncludeTax, bool shippingIncludesTax, bool isTaxExempt, double price, double delivery, double total, double tax, double netDelivery)
    {
        _provider.Kind = kind;
        var renewal = await RenewAsync(pricesIncludeTax, shippingIncludesTax, isTaxExempt, (decimal)price, (decimal)delivery, (decimal)total);
        _provider.Calls.ShouldBeEmpty("the provider is told after the renewal is saved");

        await RetryAsync(renewal);

        (_provider.Net, _provider.NetTax).ShouldBe(((decimal)total, (decimal)tax));
        var sent = _provider.Commits.ShouldHaveSingleItem();
        sent.ShippingAmount.ShouldBe((decimal)netDelivery);
        (sent.LineItems.Sum(li => (li.UnitPrice * li.Quantity) - li.Discount) + sent.ShippingAmount + sent.TotalTax).ShouldBe((decimal)total);
        sent.IsTaxExempt.ShouldBe(isTaxExempt);
        var saved = await LoadAsync(renewal);
        (saved.Total, saved.Tax).ShouldBe(((decimal)total, (decimal)tax));
        TaxTransactionRetrySchedule.IsPending(saved.ExtendedData).ShouldBeFalse();
        saved.Notes!.ShouldNotContain(n => n.Description!.Contains("tax provider"));
    }

    /// <summary>The rate came from the provider at the sale. The shop's own tax groups need not have one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RateThatOnlyTheProviderHas_IsTheTaxOfTheRenewal(bool hasTerms)
    {
        var site = CreateSite(pricesIncludeTax: true, shippingIncludesTax: true);
        var order = await site.CreateOrderAsync(price: 12m, deliveryCost: hasTerms ? 6m : 0m, taxRate: 20m);
        await ChangeAsync(async db =>
        {
            (await db.TaxGroups.SingleAsync()).TaxPercentage = 0m;
            var invoice = await db.Invoices.SingleAsync(i => i.Id == order.Id);
            invoice.ExtendedData = new(invoice.ExtendedData) { [Constants.ExtendedDataKeys.TaxProviderAlias] = "ledger" };
            if (!hasTerms)
            {
                var line = await db.LineItems.SingleAsync(li => li.Order!.InvoiceId == order.Id);
                line.ExtendedData = new(line.ExtendedData);
                line.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRenewalShipping);
            }
        });
        var subscription = await site.SubscribeAsync(order);

        // The second one is worked out from the first renewal
        for (var i = 1; i <= 2; i++)
        {
            var renewal = await site.RenewAsync(subscription, hasTerms ? 18m : 12m);
            await RetryAsync(renewal);

            renewal.Total.ShouldBe(hasTerms ? 18m : 12m);
            renewal.Tax.ShouldBe(hasTerms ? 3m : 2m);
            (_provider.Net, _provider.NetTax).ShouldBe((renewal.Total * i, renewal.Tax * i));
        }
    }

    [Theory]
    [InlineData("taxjar")]
    [InlineData("stripe")]
    public async Task RefundFailedRefundAndCancellation_FollowTheRenewal(string kind)
    {
        _provider.Kind = kind;
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m);

        // Before the sale is sent: the retry sends both
        var first = await RefundAsync(renewal, 6m);
        _provider.Calls.ShouldBeEmpty();
        await RetryAsync(renewal);
        (_provider.Net, _provider.NetTax).ShouldBe((12m, 2m));

        // The refund fails after all, and the next one uses its return
        await ChangeAsync(async db => (await db.Payments.SingleAsync(p => p.Id == first.Id)).PaymentSuccess = false);
        await RefundAsync(renewal, 9m);
        (_provider.Net, _provider.NetTax).ShouldBe((9m, 1.5m));

        await ChangeAsync(async db => (await db.Invoices.SingleAsync(i => i.Id == renewal.Id)).IsCancelled = true);
        await CreateHandler().HandleAsync(new InvoiceCancelledNotification(renewal, "Test", 1), CancellationToken.None);
        (_provider.Net, _provider.NetTax).ShouldBe((0m, 0m));
    }

    /// <summary>The gateway can report the failure just before the return is stored.</summary>
    [Theory]
    [InlineData("taxjar", true)]
    [InlineData("taxjar", false)]
    [InlineData("stripe", true)]
    [InlineData("stripe", false)]
    public async Task RefundThatFailsBeforeItsReturnIsStored_IsNotReturned(string kind, bool isSaleSentBefore)
    {
        _provider.Kind = kind;
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m);
        if (isSaleSentBefore)
        {
            await RetryAsync(renewal);
        }

        var refund = await RefundAtGatewayAsync(renewal, "re_1", 6m);
        _beforeReturn = () => FailAtGatewayAsync(renewal, "re_1", amount: null);
        if (isSaleSentBefore)
        {
            await CreateHandler().HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
        }
        else
        {
            await RetryAsync(renewal);
        }

        _beforeReturn.ShouldBeNull();
        (_provider.Net, _provider.NetTax).ShouldBe((18m, 3m));

        await RefundAsync(renewal, 9m);
        if (TaxTransactionRetrySchedule.IsPending((await LoadAsync(renewal)).ExtendedData))
        {
            // The failure interrupted the job. It goes on a few minutes later.
            await CreateHandler().RetryAsync(renewal.Id, CancellationToken.None);
        }

        (_provider.Net, _provider.NetTax).ShouldBe((9m, 1.5m));
    }

    /// <summary>The gateway can make a refund in two parts, of which one fails while the provider is asked for the return.</summary>
    [Theory]
    [InlineData("taxjar")]
    [InlineData("stripe")]
    public async Task PartOfARefundThatFailsDuringItsReturn_IsUsedByTheNextRefund(string kind)
    {
        _provider.Kind = kind;
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m);
        await RetryAsync(renewal);

        var refund = await RefundAtGatewayAsync(renewal, "re_1,re_2", 12m);
        _provider.DuringNextCall = () => FailAtGatewayAsync(renewal, "re_2", 6m);
        await CreateHandler().HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
        _provider.Net.ShouldBe(6m);

        // An edit that changes nothing compares the sale with its returns
        await CreateHandler().HandleAsync(
            new InvoiceAggregateChangedNotification(renewal, AggregateChangeType.Updated, AggregateChangeSource.Invoice),
            CancellationToken.None);
        (await LoadAsync(renewal)).ExtendedData.ShouldNotContainKey(TaxLifecycleExtendedDataKeys.ReconciliationRequired);

        await RefundAsync(renewal, 6m);
        (_provider.Net, _provider.NetTax).ShouldBe((6m, 1m));
        await RefundAsync(renewal, 6m);
        _provider.Net.ShouldBe(0m);
    }

    [Fact]
    public async Task CancelledBeforeItWasSent_IsNeverSent()
    {
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m);
        await ChangeAsync(async db => (await db.Invoices.SingleAsync(i => i.Id == renewal.Id)).IsCancelled = true);
        await CreateHandler().HandleAsync(new InvoiceCancelledNotification(renewal, "Test", 1), CancellationToken.None);
        await RetryAsync(renewal);

        _provider.Net.ShouldBe(0m);
        TaxTransactionRetrySchedule.IsPending((await LoadAsync(renewal)).ExtendedData).ShouldBeFalse();
    }

    [Fact]
    public async Task OrderOnHold_IsReportedAfterItsRelease()
    {
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m);
        await SetStatusAsync(OrderStatus.OnHold);
        await RetryAsync(renewal);
        _provider.Calls.ShouldBeEmpty();
        TaxTransactionRetrySchedule.IsPending((await LoadAsync(renewal)).ExtendedData).ShouldBeTrue();

        await SetStatusAsync(OrderStatus.Processing);
        await CreateHandler().HandleAsync(
            new OrderStatusChangedNotification(renewal.Orders!.Single(), OrderStatus.OnHold, OrderStatus.Processing),
            CancellationToken.None);
        _provider.Net.ShouldBe(18m);

        Task SetStatusAsync(OrderStatus status) =>
            ChangeAsync(async db => (await db.Orders.SingleAsync(o => o.InvoiceId == renewal.Id)).Status = status);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(3.02, false)]
    [InlineData(2.5, true)]
    [InlineData(0, true)]
    public async Task ProviderWorksOutAnotherTax_StaffAreToldOnce_AndNothingChanges(double ownTax, bool isTold)
    {
        _provider.OwnTax = (decimal)ownTax;
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m);

        await RetryAsync(renewal);

        (_provider.Net, _provider.NetTax).ShouldBe((18m, 3m));
        var saved = await LoadAsync(renewal);
        (saved.Total, saved.Tax).ShouldBe((18m, 3m));
        var notes = saved.Notes!.Where(n => n.Description!.Contains("works out")).ToList();
        notes.Count.ShouldBe(isTold ? 1 : 0);
        notes.ShouldAllBe(n => !n.VisibleToCustomer);
    }

    /// <summary>With Stripe Tax inside Stripe Billing, Stripe files the renewal and its refunds itself.</summary>
    [Fact]
    public async Task GatewayFilesTheTax_NothingIsReportedASecondTime()
    {
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m, isTaxReportedByGateway: true);
        await RetryAsync(renewal);
        await RefundAsync(renewal, 6m);
        await PayAgainAsync(renewal);

        _provider.Calls.ShouldBeEmpty();
        (await LoadAsync(renewal)).Notes!.ShouldNotContain(n => n.Description!.Contains("tax provider"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderThatKeepsNoSales_OrNoProvider_GetsNothing(bool onlyCalculates)
    {
        _active = onlyCalculates ? new TestTaxProvider() : null;
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m);

        renewal.Tax.ShouldBe(3m);
        renewal.ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.TaxProviderAlias);
        TaxTransactionRetrySchedule.IsPending(renewal.ExtendedData).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderCannotBeLoaded_IsSentLater_OrStaffAreTold(bool isKnownFromTheLastOrder)
    {
        var site = CreateSite(true, true);
        var order = await site.CreateOrderAsync(price: 12m, deliveryCost: 6m, taxRate: 20m);
        if (isKnownFromTheLastOrder)
        {
            await ChangeAsync(async db =>
            {
                var invoice = await db.Invoices.SingleAsync(i => i.Id == order.Id);
                invoice.ExtendedData = new(invoice.ExtendedData) { [Constants.ExtendedDataKeys.TaxProviderAlias] = "ledger" };
            });
        }

        var subscription = await site.SubscribeAsync(order);
        _isProviderBroken = true;
        var renewal = await site.RenewAsync(subscription, 18m);
        _isProviderBroken = false;
        await RetryAsync(renewal);

        _provider.Net.ShouldBe(isKnownFromTheLastOrder ? 18m : 0m);
        (renewal.Notes ?? []).Any(n => n.Description!.Contains("enter this sale there by hand")).ShouldBe(!isKnownFromTheLastOrder);
    }

    /// <summary>Renewals from before this version have nothing that names the provider.</summary>
    [Fact]
    public async Task RenewalFromAnOlderVersion_IsNeverSentOnItsOwn()
    {
        _active = null;
        var renewal = await RenewAsync(true, true, false, 12m, 6m, 18m);
        _active = _provider;

        await RetryAsync(renewal);
        await RefundAsync(renewal, 6m);
        await PayAgainAsync(renewal);

        _provider.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// The provider charged 0 for a zero-rated product, while the shop's own tax group says 20. No tax was in the price, so
    /// none is stored or reported.
    /// </summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public async Task ProviderChargedNoTaxAtTheSale_TheRenewalHasNoTaxEither(bool pricesIncludeTax, bool hasDelivery, bool hasTerms)
    {
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());
        var site = CreateSite(pricesIncludeTax, pricesIncludeTax);
        var order = await site.CreateOrderAsync(price: 12m, deliveryCost: hasDelivery ? 6m : 0m, taxRate: 0m);
        await ChangeAsync(async db =>
        {
            (await db.TaxGroups.SingleAsync()).TaxPercentage = 20m;
            var invoice = await db.Invoices.SingleAsync(i => i.Id == order.Id);
            invoice.ExtendedData = new(invoice.ExtendedData) { [Constants.ExtendedDataKeys.TaxProviderAlias] = "ledger" };
            var line = await db.LineItems.SingleAsync(li => li.Order!.InvoiceId == order.Id);
            line.IsTaxable = true;
            RemoveTerms(line, hasTerms);
        });
        var subscription = await site.SubscribeAsync(order);

        // The second one must not take its rate from the first
        for (var i = 1; i <= 2; i++)
        {
            var renewal = await site.RenewAsync(subscription, hasDelivery ? 18m : 12m);
            await RetryAsync(renewal);

            renewal.Total.ShouldBe(hasDelivery ? 18m : 12m);
            (renewal.Tax, _provider.NetTax, _provider.Net).ShouldBe((0m, 0m, renewal.Total * i));
        }
    }

    /// <summary>The 0 of a free trial or an exempt customer is no rate of the product, so the shop's own rate counts.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ZeroOfATrialOrAnExemptCustomer_IsNotTheRateOfTheProduct(bool isTrial)
    {
        var site = CreateSite(true, true);
        var order = await site.CreateOrderAsync(price: 12m, deliveryCost: 0m, taxRate: 20m);
        await ChangeAsync(async db =>
        {
            var invoice = await db.Invoices.SingleAsync(i => i.Id == order.Id);
            invoice.ExtendedData = new(invoice.ExtendedData) { [Constants.ExtendedDataKeys.TaxProviderAlias] = "ledger" };
            var line = await db.LineItems.SingleAsync(li => li.Order!.InvoiceId == order.Id);
            RemoveTerms(line, hasTerms: false);
        });
        var subscription = await site.SubscribeAsync(order);
        await ChangeAsync(async db =>
        {
            var line = await db.LineItems.SingleAsync(li => li.Order!.InvoiceId == order.Id);
            line.TaxRate = 0m;
            if (isTrial)
            {
                line.Amount = 0m;
            }
            else
            {
                var invoice = await db.Invoices.SingleAsync(i => i.Id == order.Id);
                invoice.ExtendedData = new(invoice.ExtendedData) { [Constants.ExtendedDataKeys.IsTaxExempt] = true };
            }
        });

        (await site.RenewAsync(subscription, 12m)).Tax.ShouldBe(2m);
    }

    /// <summary>A shop that sold with its own rates and chose a provider later: its rate of today counts, as before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SoldWithOwnRates_ProviderChosenLater_OwnRateOfTodayCounts(bool hasTerms)
    {
        _active = null;
        var site = CreateSite(true, true);
        var order = await site.CreateOrderAsync(price: 12m, deliveryCost: 0m, taxRate: 20m);
        await ChangeAsync(async db => RemoveTerms(await db.LineItems.SingleAsync(li => li.Order!.InvoiceId == order.Id), hasTerms));
        var subscription = await site.SubscribeAsync(order);
        _active = _provider;
        (await site.RenewAsync(subscription, 12m)).Tax.ShouldBe(2m);
        await ChangeAsync(async db => (await db.TaxGroups.SingleAsync()).TaxPercentage = 25m);

        (await site.RenewAsync(subscription, 12m)).Tax.ShouldBe(2.4m);
    }

    private static void RemoveTerms(LineItem line, bool hasTerms)
    {
        if (!hasTerms)
        {
            line.ExtendedData = new(line.ExtendedData);
            line.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRenewalShipping);
        }
    }

    private SubscriptionRenewalTestHost CreateSite(bool pricesIncludeTax, bool shippingIncludesTax) =>
        new(_fixture, new MerchelloSettings { PricesIncludeTax = pricesIncludeTax, ShippingPricesIncludeTax = shippingIncludesTax });

    private async Task<Invoice> RenewAsync(
        bool pricesIncludeTax,
        bool shippingIncludesTax,
        bool isTaxExempt,
        decimal price,
        decimal delivery,
        decimal charged,
        bool isTaxReportedByGateway = false)
    {
        var site = CreateSite(pricesIncludeTax, shippingIncludesTax);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: price, deliveryCost: delivery, taxRate: 20m, isTaxExempt: isTaxExempt));
        site.BilledAtProvider.ShouldBe(charged);
        const string providerInvoiceId = "in_1";
        var result = await site.Subscriptions.ProcessRenewalWebhookAsync(SubscriptionRenewalTestHost.ProviderAlias, new SubscriptionWebhookData
        {
            ProviderSubscriptionId = subscription.ProviderSubscriptionId,
            ProviderInvoiceId = providerInvoiceId,
            Amount = charged,
            CurrencyCode = subscription.CurrencyCode,
            IsTaxReportedByProvider = isTaxReportedByGateway
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        await using var db = _fixture.CreateDbContext();
        return await site.LoadInvoiceAsync(await db.SubscriptionInvoices.Where(si => si.ProviderInvoiceId == providerInvoiceId).Select(si => si.InvoiceId).SingleAsync());
    }

    private async Task RetryAsync(Invoice invoice)
    {
        if (TaxTransactionRetrySchedule.GetRetryAtUtc((await LoadAsync(invoice)).ExtendedData) <= DateTime.UtcNow)
        {
            await CreateHandler().RetryAsync(invoice.Id, CancellationToken.None);
            _fixture.DbContext.ChangeTracker.Clear();
        }
    }

    private async Task PayAgainAsync(Invoice invoice) =>
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(invoice.Payments!.First()), CancellationToken.None);

    private async Task<Payment> RefundAsync(Invoice invoice, decimal amount)
    {
        var refund = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = -amount,
            CurrencyCode = invoice.CurrencyCode,
            PaymentSuccess = true,
            PaymentType = PaymentType.PartialRefund,
            DateCreated = DateTime.UtcNow
        };
        await ChangeAsync(db =>
        {
            db.Payments.Add(refund);
            return Task.CompletedTask;
        });
        await CreateHandler().HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
        return refund;
    }

    private async Task<Payment> RefundAtGatewayAsync(Invoice invoice, string transactionId, decimal amount)
    {
        var result = await _fixture.GetService<IPaymentService>().RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = SubscriptionRenewalTestHost.ProviderAlias,
            OriginalTransactionId = invoice.Payments!.Single().TransactionId!,
            RefundTransactionId = transactionId,
            Amount = amount,
            WebhookEventId = Guid.NewGuid().ToString("N")
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject.ShouldNotBeNull(result.Messages.FirstOrDefault()?.Message);
    }

    private async Task FailAtGatewayAsync(Invoice invoice, string transactionId, decimal? amount)
    {
        await _fixture.GetService<IPaymentService>().RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = SubscriptionRenewalTestHost.ProviderAlias,
            OriginalTransactionId = invoice.Payments!.Single().TransactionId!,
            RefundTransactionId = transactionId,
            Amount = amount,
            WebhookEventId = Guid.NewGuid().ToString("N")
        });
        _fixture.DbContext.ChangeTracker.Clear();
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.AnyAsync(p => p.InvoiceId == invoice.Id && !p.PaymentSuccess)).ShouldBeTrue();
    }

    private TaxTransactionLifecycleHandler CreateHandler() =>
        new(
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.TaxProviderManagerMock.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICurrencyService>(),
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

    private async Task ChangeAsync(Func<MerchelloDbContext, Task> change)
    {
        await using var db = _fixture.CreateDbContext();
        await change(db);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
    }
}
