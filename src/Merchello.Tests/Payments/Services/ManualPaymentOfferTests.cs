using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using static Merchello.Tests.Payments.Services.PaymentLinkTestDriver;

namespace Merchello.Tests.Payments.Services;

/// <summary>The screen offers "Record Payment" exactly when the order owes money and the service accepts a payment.</summary>
[Collection("Integration Tests")]
public class ManualPaymentOfferTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly PaymentLinkTestDriver _driver;

    public ManualPaymentOfferTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _driver = new PaymentLinkTestDriver(fixture);
    }

    [Fact]
    public async Task AfterUnmatchedMoneyWasGivenBack_APaymentCanBeRecorded()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _driver.PayAsync(invoice, new PaymentResult { Success = false, IsTransientFailure = true, NeedsSettlement = true, TransactionId = "odd", ErrorMessage = "Taken, not matched" });
        await _driver.LetTimePassAsync(invoice, TimeSpan.FromHours(2));
        var unmatched = Ok(await RecordAsync(invoice));
        Ok(await RefundAsync(unmatched));

        await ShouldBeOfferedAsync(invoice, true);
        (await ShouldBeOfferedAsync(invoice, false)).BalanceDue.ShouldBe(0m);
    }

    [Fact]
    public async Task AnUnpaidOrder_IsOffered_AndAPaidOneIsNot()
    {
        var invoice = await _driver.CreateInvoiceAsync();

        await ShouldBeOfferedAsync(invoice, true);
        await ShouldBeOfferedAsync(invoice, false);
    }

    [Fact]
    public async Task AnOrdinaryRefund_IsNotOfferedAndNotAccepted()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await RefundAsync(Ok(await _driver.RecordAsync(invoice, 100m))));

        await ShouldBeOfferedAsync(invoice, false);
        (await RecordAsync(invoice)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task APartRefundOfAPaidOrder_IsNotAskedFor_ButCanBeRecorded()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await RefundAsync(Ok(await _driver.RecordAsync(invoice, 100m)), 30m));

        var status = await ShouldBeOfferedAsync(invoice, true);

        status.BalanceDue.ShouldBe(30m);
        (status.BalanceStatus, status.BalanceStatusCssClass, status.BalanceStatusLabel).ShouldBe(("Balanced", "balanced", ""));
    }

    [Fact]
    public async Task ACancelledOrder_IsNotOfferedAndNotAccepted()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        await _fixture.GetService<IInvoiceService>().CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test", AuthorName = "Sam" });

        await ShouldBeOfferedAsync(invoice, false);
        (await RecordAsync(invoice)).Success.ShouldBeFalse();
    }

    /// <summary>Records the payment when it is offered.</summary>
    private async Task<PaymentStatusDto> ShouldBeOfferedAsync(Invoice invoice, bool isOffered)
    {
        using var scope = _fixture.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<PaymentsApiController>(scope.ServiceProvider);
        var status = (await controller.GetPaymentStatus(invoice.Id)).ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<PaymentStatusDto>();
        status.CanRecordPayment.ShouldBe(isOffered, status.StatusDisplay);
        if (isOffered)
        {
            Ok(await RecordAsync(invoice));
        }

        return status;
    }

    private Task<Core.Shared.Models.CrudResult<Payment>> RecordAsync(Invoice invoice) =>
        _driver.Payments.RecordManualPaymentAsync(new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = 100m, PaymentMethod = "Bank" });

    private Task<Core.Shared.Models.CrudResult<Payment>> RefundAsync(Payment payment, decimal amount = 100m) =>
        _driver.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = amount, Reason = "Given back" });
}
