using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// A payment, capture or refund that the gateway gave no answer about is unfinished business, like an open order. It stops
/// the erasure until staff say otherwise, and stays known after it.
/// </summary>
[Collection("Integration Tests")]
public class ErasureWithUnansweredPaymentTests : IClassFixture<ServiceTestFixture>
{
    private const string Email = "ali@example.com";

    private readonly ServiceTestFixture _fixture;
    private readonly ICustomerPrivacyService _privacy;

    public ErasureWithUnansweredPaymentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _privacy = _fixture.GetService<ICustomerPrivacyService>();
    }

    [Theory]
    [InlineData("payment")]
    [InlineData("capture")]
    [InlineData("refund")]
    [InlineData("unreadable")]
    public async Task Erasure_WaitsForTheAnswer_UnlessStaffOverrideIt(string open)
    {
        var (customerId, invoice, payment) = await CreateAsync(open);

        var summary = (await _privacy.GetPrivacySummaryAsync(customerId)).ResultObject!;
        var refused = await EraseAsync(customerId, isOverridden: false);

        summary.OpenOrderCount.ShouldBe(0);
        JsonSerializer.Serialize(summary).ShouldContain($"\"UnansweredPaymentInvoiceNumbers\":[\"{invoice.InvoiceNumber}\"]");
        summary.CanErase.ShouldBeTrue("staff can override it, as for open orders");
        refused.Item1.ShouldBeFalse();
        refused.Item2.ShouldStartWith("Conflict:");
        refused.Item2.ShouldContain(invoice.InvoiceNumber);

        var erased = await EraseAsync(customerId, isOverridden: true);

        erased.Item1.ShouldBeTrue(erased.Item2);
        var after = await _fixture.DbContext.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
        JsonSerializer.Serialize(after.ExtendedData).ShouldNotContain("for Ali");
        (open switch
        {
            "capture" => CaptureAttempts.FindOpen(after, after.Payments!.Single(p => p.Id == payment.Id)) != null,
            "refund" => RefundAttempts.GetUnanswered(after).Count == 1,
            _ => PaymentAttempts.HasUnclear(after)
        }).ShouldBeTrue("nothing may be charged or paid back a second time");
    }

    [Theory]
    [InlineData("answered")]
    [InlineData("weeks ago")]
    [InlineData("cancelled by staff")]
    public async Task Erasure_DoesNotWait_WhenNothingCanCome(string payment)
    {
        var (customerId, _, _) = await CreateAsync(payment);

        var erased = await EraseAsync(customerId, isOverridden: false);

        erased.Item1.ShouldBeTrue(erased.Item2);
    }

    private async Task<(Guid CustomerId, Invoice Invoice, Payment Payment)> CreateAsync(string open)
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer(Email, "Ali", "");
        var invoice = data.CreateInvoice(Email, 10m, customer);
        var order = data.CreateOrder(invoice);
        order.Status = OrderStatus.Completed;
        var payment = data.CreatePayment(invoice, 10m, currencyCode: invoice.CurrencyCode);
        payment.PaymentProviderAlias = "ali";
        invoice.ExtendedData["GiftText"] = "for Ali";
        switch (open)
        {
            case "capture":
                payment.CaptureStatus = PaymentCaptureStatus.Authorized;
                CaptureAttempts.Save(invoice, CaptureAttempts.Create(invoice, payment, "click", 10m, false, DateTime.UtcNow));
                break;
            case "refund":
                RefundAttempts.Save(invoice, new RefundAttempt
                {
                    Id = Guid.NewGuid(), PaymentId = payment.Id, Key = "ali", Amount = 10m, StartedUtc = DateTime.UtcNow, SentUtc = DateTime.UtcNow, IsUnknown = true
                });
                break;
            case "unreadable":
                invoice.ExtendedData[PaymentAttempts.Key] = "[{\"Key\":\"k1\",\"Provider[Redacted]as\":\"stripe\"}]";
                break;
            default:
                PaymentAttempts.Save(invoice, new PaymentAttempt
                {
                    Key = "k1",
                    ProviderAlias = "ali",
                    GatewayInvoiceId = invoice.Id,
                    State = open switch
                    {
                        "answered" => PaymentAttemptState.Paid,
                        "cancelled by staff" => PaymentAttemptState.Unsettled,
                        _ => PaymentAttemptState.Unknown
                    },
                    SentUtc = open == "weeks ago" ? DateTime.UtcNow.AddDays(-20) : DateTime.UtcNow
                });
                invoice.IsCancelled = open == "cancelled by staff";
                break;
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (customer.Id, invoice, payment);
    }

    private async Task<(bool, string)> EraseAsync(Guid customerId, bool isOverridden)
    {
        var erased = await _privacy.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerId, Reason = "GDPR", AllowEraseWithOpenOrders = isOverridden
        });
        return (erased.Success, string.Join("; ", erased.Messages.Select(m => m.Message)));
    }
}
