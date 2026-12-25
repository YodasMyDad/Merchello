using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// In a customer's own records, an address that is stuck to other text is more likely theirs than someone else's.
/// It goes, or staff are told where it still is.
/// </summary>
[Collection("Integration Tests")]
public class OwnRecordAddressErasureTests
{
    private const string Email = "jo@example.com";
    private const string Warning = "may still hold this customer's address";
    private readonly ServiceTestFixture _fixture;

    public OwnRecordAddressErasureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData("Refund-jo@example.com")]
    [InlineData("customer_jo@example.com")]
    [InlineData("Email.jo@example.com")]
    [InlineData("1.jo@example.com wants a refund")]
    [InlineData("Mail jo@example.com.thanks")]
    [InlineData("E-Mailjo@example.com")]
    [InlineData("jo@example.comThanks")]
    [InlineData("https://shop.example/?refund-jo%40example.com")]
    public async Task AddressStuckToOtherText_InTheCustomersOwnOrder_IsReported(string note)
    {
        var (customer, invoice) = await CreateOrderAsync(i => i.CancellationReason = note);

        var warnings = await EraseAsync(customer);

        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.SingleAsync()).CancellationReason.ShouldBe(note, "it can be someone else's, so it is not changed");
        warnings.ShouldHaveSingleItem().ShouldContain($"Invoice {invoice.Id}");
        warnings[0].ShouldContain(Warning);
    }

    [Fact]
    public async Task AddressStuckToOtherText_InTheHistoryOfTheOrder_IsReported()
    {
        AuditTrailEntry? entry = null;
        var (customer, _) = await CreateOrderAsync(i =>
        {
            entry = CreateAuditEntry("Invoice", i.Id, "Note added: Refund-jo@example.com");
            _fixture.DbContext.AuditTrailEntries.Add(entry);
        });

        (await EraseAsync(customer)).ShouldHaveSingleItem().ShouldContain($"AuditTrailEntry {entry!.Id}");
    }

    [Theory]
    [InlineData("Refund for jo@example.com")]
    [InlineData("Refund for nobody")]
    public async Task OrderWithoutALeftOver_GivesNoWarning(string note)
    {
        var (customer, _) = await CreateOrderAsync(i => i.CancellationReason = note);

        (await EraseAsync(customer)).ShouldBeEmpty();

        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.SingleAsync()).CancellationReason!.ShouldNotContain(Email);
    }

    [Fact]
    public async Task LongerAddressOfSomeoneElse_InTheirOwnRecords_GivesNoWarning()
    {
        var (customer, _) = await CreateOrderAsync(_ =>
            _fixture.DbContext.AuditTrailEntries.Add(CreateAuditEntry("Customer", Guid.NewGuid(), "Address changed to mary.jo@example.com")));

        (await EraseAsync(customer)).ShouldBeEmpty();
    }

    [Fact]
    public async Task HardDelete_ReportsItToo()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email, "Jo", "Bloggs");
        var entry = CreateAuditEntry("Customer", customer.Id, "x");
        entry.UserName = "Refund-jo@example.com";
        _fixture.DbContext.AuditTrailEntries.Add(entry);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using var scope = _fixture.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICustomerService>().DeleteAsync(customer.Id);

        result.Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        var kept = await db.AuditTrailEntries.AnyAsync(e => e.UserName != null && e.UserName.Contains(Email));
        result.Messages.Any(m => m.Message!.Contains(Warning)).ShouldBe(kept);
    }

    private AuditTrailEntry CreateAuditEntry(string entityType, Guid entityId, string description) =>
        _fixture.GetService<AuditTrailEntryFactory>().Create(new CreateAuditTrailEntryParameters
        {
            EntityType = entityType,
            EntityId = entityId,
            Action = AuditAction.Updated,
            ActionDescription = description
        });

    private async Task<(Customer Customer, Invoice Invoice)> CreateOrderAsync(Action<Invoice> change)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email, "Jo", "Bloggs");
        var invoice = builder.CreateInvoice(total: 10m, customer: customer);
        change(invoice);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (customer, invoice);
    }

    private async Task<List<string>> EraseAsync(Customer customer)
    {
        using var scope = _fixture.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICustomerPrivacyService>()
            .EraseCustomerAsync(new EraseCustomerParameters { CustomerId = customer.Id, Reason = "GDPR" });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!.Warnings;
    }
}
