using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Controllers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// An order can belong to a customer record with a look-alike address. Its buyer is somebody else, whose order and
/// postal address do not belong on the statement that staff send to the customer.
/// </summary>
[Collection("Integration Tests")]
public class StatementOfALookAlikeOrderTests
{
    private const string RecordEmail = "jo@strasse.example";
    private const string BuyerEmail = "jo@straße.example";
    private readonly ServiceTestFixture _fixture;

    public StatementOfALookAlikeOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(BuyerEmail, Constants.ExtendedDataKeys.PlacedWithOtherAddress, false)]
    [InlineData(BuyerEmail, null, true)] // Placed with the address that the customer had then
    [InlineData(RecordEmail, null, true)] // Ordered without signing in, with the customer's own address
    [InlineData(BuyerEmail, Constants.ExtendedDataKeys.AssignedToCustomerByStaff, true)] // Staff decided that it is the customer's
    public async Task Statement_HasOnlyTheOrdersOfTheCustomer(string orderEmail, string? otherMark, bool isIncluded)
    {
        var customerId = await SeedAsync(orderEmail, otherMark, orderDate: DateTime.UtcNow.AddDays(-2));

        var statement = await GetStatementAsync(customerId);

        statement.Lines.Count(l => l.Type == "Invoice").ShouldBe(isIncluded ? 2 : 1);
        statement.ClosingBalance.ShouldBe(isIncluded ? 140m : 100m);
        statement.Aging.Total.ShouldBe(isIncluded ? 140m : 100m);
        statement.BillingAddress.ShouldNotBeNull().AddressOne.ShouldBe(isIncluded ? "2 Second Street" : "1 First Street");
        statement.OmittedInvoiceCount.ShouldBe(isIncluded ? 0 : 1);
    }

    [Theory]
    [InlineData(Constants.ExtendedDataKeys.PlacedWithOtherAddress, 100)]
    [InlineData(null, 140)] // Control
    public async Task OutstandingInvoicesAndBalance_AgreeWithTheStatement(string? otherMark, int expected)
    {
        var customerId = await SeedAsync(BuyerEmail, otherMark, orderDate: DateTime.UtcNow.AddDays(-2));
        var service = CreateService();

        (await service.GetOutstandingBalanceAsync(customerId)).TotalOutstanding.ShouldBe(expected);
        (await service.GetOutstandingInvoicesForCustomerAsync(customerId)).Sum(i => i.BalanceDue).ShouldBe(expected);
        (await GetStatementAsync(customerId)).ClosingBalance.ShouldBe(expected);
    }

    /// <summary>
    /// Staff enter an order for a trade customer, with exactly the customer's address. Later the customer gets a new
    /// address, and still owes the order.
    /// </summary>
    [Theory]
    [InlineData(false)] // Control
    [InlineData(true)]
    public async Task Statement_KeepsWhatTheCustomerOwes_AfterTheCustomersAddressChanged(bool hasNewAddress)
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("accounts@trade.example");
        customer.MemberKey = Guid.NewGuid();
        customer.HasAccountTerms = true;
        customer.PaymentTermsDays = 30;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var created = await _fixture.GetService<IInvoiceService>().CreateManualOrderAsync(
            new CreateManualOrderDto
            {
                BillingAddress = new AddressDto { Name = "Trade", Email = customer.Email, AddressOne = "1 High Street", TownCity = "London", PostalCode = "N1 1AA", CountryCode = "GB" }
            },
            authorId: null,
            authorName: "Staff");
        created.Success.ShouldBeTrue(created.ErrorMessage);
        await using (var db = _fixture.CreateDbContext())
        {
            var invoice = await db.Invoices.SingleAsync(i => i.Id == created.Data!.InvoiceId);
            invoice.CustomerId.ShouldBe(customer.Id);
            invoice.SubTotal = invoice.Total = 250m; // The lines are added in the edit dialog
            if (hasNewAddress)
            {
                (await db.Customers.SingleAsync(c => c.Id == customer.Id)).Email = "finance@trade.example";
            }

            await db.SaveChangesAsync();
        }

        var statement = await GetStatementAsync(customer.Id);

        statement.ClosingBalance.ShouldBe(250m, $"left out: {statement.OmittedInvoiceCount}");
    }

    [Fact]
    public async Task OrderAfterThePeriod_IsNotReportedAsLeftOut()
    {
        var customerId = await SeedAsync(BuyerEmail, Constants.ExtendedDataKeys.PlacedWithOtherAddress, orderDate: DateTime.UtcNow.AddDays(-2));

        var statement = await GetStatementAsync(customerId, periodEnd: DateTime.UtcNow.AddDays(-5));

        statement.OmittedInvoiceCount.ShouldBe(0);
        statement.BillingAddress.ShouldNotBeNull().AddressOne.ShouldBe("1 First Street");
    }

    [Fact]
    public async Task Pdf_ComesWithTheNumberOfInvoicesThatWereLeftOut()
    {
        var customerId = await SeedAsync(BuyerEmail, Constants.ExtendedDataKeys.PlacedWithOtherAddress, orderDate: DateTime.UtcNow.AddDays(-2));

        var pdf = await CreateService().GenerateStatementAsync(new GenerateStatementParameters { CustomerId = customerId });

        pdf.Pdf.ShouldNotBeEmpty();
        pdf.OmittedInvoiceCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(2, "2")]
    public async Task Download_TellsStaffHowManyInvoicesWereLeftOut(int omitted, string? expectedHeader)
    {
        var customer = _fixture.CreateDataBuilder().CreateCustomer(RecordEmail);
        var customers = new Mock<ICustomerService>();
        customers.Setup(c => c.GetByIdAsync(customer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(customer);
        var statements = new Mock<IStatementService>();
        statements.Setup(s => s.GenerateStatementAsync(It.IsAny<GenerateStatementParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerStatementPdf([1], omitted));
        var controller = new CustomersApiController(
            customers.Object,
            Mock.Of<ICustomerSegmentService>(),
            statements.Object,
            Options.Create(new MerchelloSettings()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        (await controller.GenerateStatement(customer.Id, null, null, CancellationToken.None)).ShouldBeOfType<FileContentResult>();

        controller.Response.Headers["X-Merchello-Statement-Omitted-Invoices"].FirstOrDefault().ShouldBe(expectedHeader);
    }

    private IStatementService CreateService() =>
        ActivatorUtilities.CreateInstance<StatementService>(_fixture.CreateScope().ServiceProvider);

    private Task<CustomerStatementDto> GetStatementAsync(Guid customerId, DateTime? periodEnd = null) =>
        CreateService().GetStatementDataAsync(
            new GenerateStatementParameters { CustomerId = customerId, PeriodStart = DateTime.UtcNow.AddDays(-30), PeriodEnd = periodEnd });

    private async Task<Guid> SeedAsync(string orderEmail, string? otherMark, DateTime orderDate)
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer(RecordEmail);
        customer.MemberKey = Guid.NewGuid();

        var own = data.CreateInvoice(total: 100m, customer: customer);
        own.DateCreated = DateTime.UtcNow.AddDays(-10);
        own.BillingAddress.Email = RecordEmail;
        own.BillingAddress.AddressOne = "1 First Street";

        var marked = data.CreateInvoice(total: 40m, customer: customer);
        marked.DateCreated = orderDate;
        marked.BillingAddress.Email = orderEmail;
        marked.BillingAddress.AddressOne = "2 Second Street";
        marked.ExtendedData[Constants.ExtendedDataKeys.PlacedWithoutAccount] = true;
        if (otherMark != null)
        {
            marked.ExtendedData[otherMark] = true;
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return customer.Id;
    }
}
