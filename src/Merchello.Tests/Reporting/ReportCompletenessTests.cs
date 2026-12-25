using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Models;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// Reports leave no money out, count only goods, and never pass off part of the orders as all of them.
/// </summary>
[Collection("Integration Tests")]
public class ReportCompletenessTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReportCompletenessTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task PaymentReconciliation_KeepsThePaymentsOfCancelledAndDeletedInvoices()
    {
        var builder = _fixture.CreateDataBuilder();
        AddPaid(100m);
        AddPaid(40m).IsCancelled = true;
        AddPaid(25m).IsDeleted = true;
        var disputed = AddPaid(10m);
        disputed.IsCancelled = true;
        var payment = disputed.Payments!.Single();
        (payment.IsDisputed, payment.DisputeStatus) = (true, "open");
        (payment.DateCreated, payment.DateDisputedUtc) = (DateTime.UtcNow.AddDays(-40), DateTime.UtcNow);
        await builder.SaveChangesAsync();

        var report = await _fixture.GetService<IFinancialReportingService>().GetPaymentReconciliationReportAsync(
            new PaymentReconciliationReportParameters { StartDate = DateTime.UtcNow.AddDays(-1), EndDate = DateTime.UtcNow.AddDays(1) });

        report.TotalCaptured.ShouldBe(165m);
        report.Items.Sum(i => i.OpenDisputeAmount).ShouldBe(10m);

        Invoice AddPaid(decimal total)
        {
            var invoice = builder.CreateInvoice(total: total);
            builder.CreatePayment(invoice);
            return invoice;
        }
    }

    /// <summary>
    /// Cancelling an order does not release a hold on the customer's card. It stays open until staff void it.
    /// </summary>
    [Fact]
    public async Task PaymentReconciliation_ShowsHoldsOnCancelledInvoicesUntilTheyAreVoided()
    {
        var builder = _fixture.CreateDataBuilder();
        AddHold(30m, PaymentCaptureStatus.Authorized);
        AddHold(20m, PaymentCaptureStatus.Voided);
        await builder.SaveChangesAsync();

        var report = await _fixture.GetService<IFinancialReportingService>().GetPaymentReconciliationReportAsync(
            new PaymentReconciliationReportParameters { StartDate = DateTime.UtcNow.AddDays(-1), EndDate = DateTime.UtcNow.AddDays(1) });

        report.TotalAuthorizedPending.ShouldBe(30m);
        report.TotalCaptured.ShouldBe(0m);

        void AddHold(decimal total, PaymentCaptureStatus status)
        {
            var invoice = builder.CreateInvoice(total: total);
            invoice.IsCancelled = true;
            builder.CreatePayment(invoice).CaptureStatus = status;
        }
    }

    [Fact]
    public async Task ItemsOrderedToday_CountsGoodsAndNotDiscountsOrFees()
    {
        var builder = _fixture.CreateDataBuilder();
        var order = builder.CreateOrder(builder.CreateInvoice(total: 100m));
        var line = builder.CreateLineItem(order, name: "Coat", quantity: 2, amount: 40m);
        builder.CreateLineItem(order, name: "Gift card", quantity: 1, amount: 20m).LineItemType = LineItemType.GiftCard;
        builder.CreateDiscountLineItem(order, line, 5m);
        builder.CreateOrderLevelDiscount(order, 3m);
        builder.CreateLineItem(order, name: "Card fee", quantity: 1, amount: 1m).LineItemType = LineItemType.PaymentFee;
        await builder.SaveChangesAsync();

        (await CreateReportingService(50).GetOrderStatsAsync()).ItemsOrderedToday.ShouldBe(3);
    }

    [Fact]
    public async Task OrderExport_ThatIsTooLarge_IsRefusedInsteadOfCutOff()
    {
        var builder = _fixture.CreateDataBuilder();
        for (var i = 0; i < 3; i++)
        {
            builder.CreateInvoice(total: 100m);
        }

        await builder.SaveChangesAsync();
        var (from, to) = (DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));

        (await CreateReportingService(maxExportRows: 3).GetOrdersForExportAsync(from, to)).Count.ShouldBe(3);
        await Should.ThrowAsync<OrderExportTooLargeException>(() => CreateReportingService(maxExportRows: 2).GetOrdersForExportAsync(from, to));

        var answer = await CreateController(CreateReportingService(maxExportRows: 2))
            .ExportOrders(new ExportOrderDto { FromDate = from, ToDate = to }, CancellationToken.None);
        answer.ShouldBeOfType<BadRequestObjectResult>().Value!.ToString()!.ShouldContain("2");
    }

    private ReportingService CreateReportingService(int maxExportRows) => new(
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        _fixture.GetService<IPaymentService>(),
        _fixture.GetService<ICurrencyService>(),
        Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }))
    {
        MaxOrdersExportRows = maxExportRows
    };

    private static OrdersApiController CreateController(IReportingService reportingService) => new(
        Mock.Of<IPaymentService>(),
        Mock.Of<IInvoiceService>(),
        Mock.Of<IInvoiceEditService>(),
        Mock.Of<ICustomerService>(),
        Mock.Of<IFulfilmentSubmissionService>(),
        Mock.Of<IShipmentService>(),
        reportingService,
        Mock.Of<IStatementService>(),
        Mock.Of<IProductService>(),
        Mock.Of<IAddressLookupService>(),
        Mock.Of<IOrdersDtoMapper>(),
        Mock.Of<IOrdersRequestMapper>(),
        Mock.Of<IBackOfficeSecurityAccessor>());
}
