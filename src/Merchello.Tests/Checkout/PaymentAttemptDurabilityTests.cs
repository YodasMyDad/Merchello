using System.Data.Common;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Tax.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// What is known about a payment stays on the invoice, whatever else is saved there at the same moment. A lost attempt means
/// that the shopper can be charged twice.
/// </summary>
[Collection("Integration Tests")]
public class PaymentAttemptDurabilityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly CheckoutPaymentTestDriver _shopper;

    public PaymentAttemptDurabilityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _shopper = new CheckoutPaymentTestDriver(fixture);
    }

    private static string NewKey() => $"pay_{Guid.NewGuid():N}";

    /// <summary>
    /// Both read the invoice, ask the tax provider, and save much later. The shopper pays in between, on another server.
    /// </summary>
    [Theory]
    [InlineData("edit")]
    [InlineData("discount")]
    public async Task StaffChangeTheInvoice_WhileTheShopperPays_KeepsThePayment(string change)
    {
        var invoice = await OpenInvoiceAsync();
        var discount = await CreateDiscountAsync();
        var key = NewKey();
        var claims = new List<PaymentAttemptClaim>();
        _fixture.TaxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (claims.Count == 0)
                {
                    claims.Add(await StartAsync(Ledger(), invoice.Id, key));
                }

                return (RegisteredTaxProvider?)null;
            });

        if (change == "edit")
        {
            var line = _fixture.DbContext.LineItems.AsNoTracking().Single(li => li.Order!.InvoiceId == invoice.Id);
            var edited = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = invoice.Id,
                Request = new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = line.Id, Quantity = 2 }] },
                AuthorName = "Staff"
            });
            edited.Success.ShouldBeTrue(edited.ErrorMessage);
        }
        else
        {
            var applied = await _shopper.Invoices.ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
            {
                InvoiceId = invoice.Id,
                DiscountId = discount.Id,
                AuthorName = "Staff"
            });
            applied.Success.ShouldBeTrue(applied.Messages.FirstOrDefault()?.Message);
        }

        claims.ShouldHaveSingleItem().Attempt.ShouldNotBeNull();
        var after = await LoadAsync(invoice.Id);
        after.Total.ShouldBe(change == "edit" ? 200m : 90m);
        after.ExtendedData.ShouldContainKey("TaxIsEstimated", "what the change itself says about the tax is saved too");
        PaymentAttempts.Find(after, key).ShouldNotBeNull().State.ShouldBe(PaymentAttemptState.Sent);
        InFlightPayment.IsMarked(after).ShouldBeTrue();
        (await StartAsync(Ledger(), invoice.Id, NewKey())).Refusal.ShouldNotBeNull("another payment must wait");
    }

    /// <summary>
    /// The bank said no, and saving that lost to another write. Without another try the shopper would wait 15 minutes.
    /// </summary>
    [Fact]
    public async Task Declined_AndSavingItDeadlocks_TheNextCardIsTakenAtOnce()
    {
        var invoice = await OpenInvoiceAsync();
        var deadlocks = new InvoiceSaveDeadlocks(2) { IsArmed = false };
        var ledger = Ledger(_fixture.CreateScopeProvider(deadlocks));
        var claim = await StartAsync(ledger, invoice.Id, NewKey());
        deadlocks.IsArmed = true;

        var answer = await ledger.FinishAsync(claim, PaymentResult.Declined("No"));

        deadlocks.Left.ShouldBe(0);
        answer.IsTransientFailure.ShouldBeFalse();
        var after = await LoadAsync(invoice.Id);
        PaymentAttempts.Find(after, claim.Attempt!.Key)!.State.ShouldBe(PaymentAttemptState.Failed);
        InFlightPayment.IsMarked(after).ShouldBeFalse();
        (await StartAsync(Ledger(), invoice.Id, NewKey())).Attempt.ShouldNotBeNull();
    }

    /// <summary>The same for a payment that was not sent after all, and for one that took no money.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaymentEnds_AndSavingItDeadlocks_TheNextCardIsTakenAtOnce(bool isCancelled)
    {
        var invoice = await OpenInvoiceAsync();
        var deadlocks = new InvoiceSaveDeadlocks(2) { IsArmed = false };
        var ledger = Ledger(_fixture.CreateScopeProvider(deadlocks));
        var claim = await StartAsync(ledger, invoice.Id, NewKey());
        deadlocks.IsArmed = true;

        await (isCancelled ? ledger.CancelAsync(claim) : ledger.EndAsync(invoice.Id, claim.Attempt!.Key, "stripe"));

        deadlocks.Left.ShouldBe(0);
        (await StartAsync(Ledger(), invoice.Id, NewKey())).Attempt.ShouldNotBeNull();
    }

    private async Task<Invoice> OpenInvoiceAsync()
    {
        await _shopper.StartCheckoutAsync();
        return await _shopper.OpenPaymentFormForInvoiceAsync();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _shopper.LoadAsync(invoiceId);
    }

    private async Task<Discount> CreateDiscountAsync()
    {
        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Ten off",
            Status = DiscountStatus.Active,
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "TENOFF",
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        await using var db = _fixture.CreateDbContext();
        db.Discounts.Add(discount);
        await db.SaveChangesAsync();
        return discount;
    }

    private PaymentAttemptLedger Ledger(IEFCoreScopeProvider<MerchelloDbContext>? scopeProvider = null) => new(
        scopeProvider ?? _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        _fixture.PaymentProviderManagerMock.Object,
        NullLogger.Instance);

    private static Task<PaymentAttemptClaim> StartAsync(PaymentAttemptLedger ledger, Guid invoiceId, string key) =>
        ledger.StartAsync(
            new PaymentAttemptRequest { InvoiceId = invoiceId, ProviderAlias = "stripe", Key = key, IsClientKey = true },
            CancellationToken.None);

    /// <summary>Makes the next saves of an invoice the victim of a deadlock.</summary>
    private sealed class InvoiceSaveDeadlocks(int count) : DbCommandInterceptor
    {
        public int Left { get; private set; } = count;

        public bool IsArmed { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            FailWhenDue(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            FailWhenDue(command);
            return ValueTask.FromResult(result);
        }

        private void FailWhenDue(DbCommand command)
        {
            if (!IsArmed || Left == 0 || !command.CommandText.Replace('[', '"').Replace(']', '"').Contains("UPDATE \"merchelloInvoices\""))
            {
                return;
            }

            Left--;
            throw SqlServerDeadlock.CreateException();
        }
    }
}
