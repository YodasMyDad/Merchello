using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Tax.Handlers;

/// <summary>
/// A tax provider cannot take a return back. When the refund failed, the next refund uses the return that is there.
/// </summary>
[Collection("Integration Tests")]
public class FailedRefundTaxReturnTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private readonly List<TaxTransactionRefundRequest> _returns = [];
    private Invoice _invoice = null!;
    private Payment _payment = null!;
    private TaxTransactionLifecycleHandler _handler = null!;

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var data = fixture.CreateDataBuilder();
        _invoice = data.CreateInvoice(total: 110m);
        _invoice.AdjustedSubTotal = _invoice.SubTotal = 100m;
        _invoice.Tax = 10m;
        _invoice.CurrencyCode = _invoice.StoreCurrencyCode = "USD";
        _invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = "avalara";
        _invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = "T1";
        _invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId] = "T1";
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var provider = new Mock<TaxProviderBase> { CallBase = true };
        provider.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata("avalara", "avalara", "icon", "Test", true, true));
        provider.As<ITaxTransactionLifecycleProvider>()
            .Setup(p => p.RefundTransactionAsync(It.IsAny<TaxTransactionRefundRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TaxTransactionRefundRequest request, CancellationToken _) =>
            {
                _returns.Add(request);
                return TaxTransactionLifecycleResult.Succeeded(request.RefundReference);
            });
        var manager = new Mock<ITaxProviderManager>();
        manager.Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredTaxProvider(provider.Object, new TaxProviderSetting { ProviderKey = "avalara", IsEnabled = true }, configuration: null)]);
        _handler = new TaxTransactionLifecycleHandler(
            fixture.GetService<IInvoiceService>(),
            Payments,
            manager.Object,
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            fixture.GetService<ICurrencyService>(),
            NullLogger<TaxTransactionLifecycleHandler>.Instance);
        _payment = (await Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = _invoice.Id, ProviderAlias = "stripe", TransactionId = "pay_1", Amount = 110m, CurrencyCode = "USD"
        })).ResultObject!;
        fixture.DbContext.ChangeTracker.Clear();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Refunds in order. "x" after an amount: that refund fails.</summary>
    [Theory]
    [InlineData("110", 110)]
    [InlineData("110x 110", 110)]
    [InlineData("110x 110x 110", 110)]
    [InlineData("55x 55 55", 110)]
    [InlineData("55x 33", 55)] // More was returned than refunded, until the rest is refunded too
    [InlineData("55x 33 77", 110)]
    [InlineData("33x 55", 55)]
    [InlineData("33 33x 33", 66)]
    public async Task TaxIsReturnedOnce(string refunds, int expectedReturned)
    {
        await RefundAllAsync(refunds);

        _returns.Sum(r => r.RefundAmount).ShouldBe(expectedReturned);
        _returns.Sum(r => r.RefundTaxAmount).ShouldBe(expectedReturned / 11m, 0.01m);
    }

    [Theory]
    [InlineData("110x", 110)]
    [InlineData("55x", 110)]
    [InlineData("55x 55", 110)]
    public async Task CancelledInvoice_ReturnsTheRest(string refunds, int expectedReturned)
    {
        await RefundAllAsync(refunds);
        await using var db = fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == _invoice.Id);

        await _handler.HandleAsync(new InvoiceCancelledNotification(invoice, "Cancelled", 1), CancellationToken.None);

        _returns.Sum(r => r.RefundAmount).ShouldBe(expectedReturned);
        _returns.Sum(r => r.RefundTaxAmount).ShouldBe(expectedReturned / 11m, 0.01m);
    }

    [Fact]
    public async Task StaffAreTold_OnlyWhenTheProviderHasAReturn()
    {
        var notes = new FailedRefundTaxNoteHandler(
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), NullLogger<FailedRefundTaxNoteHandler>.Instance);
        var known = await RefundAsync("re_1", 40m);
        var unknown = await RefundAsync("re_2", 30m, isReturned: false);

        await notes.HandleAsync(new PaymentRefundFailedNotification(unknown, null), CancellationToken.None);
        await notes.HandleAsync(new PaymentRefundFailedNotification(known, null), CancellationToken.None);
        await notes.HandleAsync(new PaymentRefundFailedNotification(known, null), CancellationToken.None);

        await using var db = fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == _invoice.Id)).Notes
            .Where(n => n.Description!.Contains("tax return"))
            .ShouldHaveSingleItem().Description!.ShouldStartWith("The refund of 40.00 USD failed, but avalara already has a tax return for it.");
    }

    private IPaymentService Payments => fixture.GetService<IPaymentService>();

    private async Task RefundAllAsync(string refunds)
    {
        foreach (var (step, index) in refunds.Split(' ').Select((s, i) => (s, i)))
        {
            await RefundAsync($"re_{index}", decimal.Parse(step.TrimEnd('x')));
            if (step.EndsWith('x'))
            {
                (await Payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
                {
                    ProviderAlias = "stripe", RefundTransactionId = $"re_{index}", OriginalTransactionId = "pay_1"
                })).Success.ShouldBeTrue();
                fixture.DbContext.ChangeTracker.Clear();
            }
        }
    }

    private async Task<Payment> RefundAsync(string transactionId, decimal amount, bool isReturned = true)
    {
        var result = await Payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe", OriginalTransactionId = "pay_1", RefundTransactionId = transactionId, Amount = amount
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        fixture.DbContext.ChangeTracker.Clear();
        if (isReturned)
        {
            await _handler.HandleAsync(new PaymentRefundedNotification(_payment, result.ResultObject!), CancellationToken.None);
        }

        return result.ResultObject!;
    }
}
