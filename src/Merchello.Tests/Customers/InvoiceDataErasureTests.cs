using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// What an erasure does with the values the shop keeps next to an invoice and an order.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceDataErasureTests
{
    private const string Email = "erase.me@example.com";
    private readonly ServiceTestFixture _fixture;
    private readonly ICustomerPrivacyService _privacy;

    public InvoiceDataErasureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _privacy = _fixture.GetService<ICustomerPrivacyService>();
    }

    [Fact]
    public async Task EveryRemovedKey_IsGone_AndOtherValuesStay()
    {
        var keys = GdprDataManifest.RemovedKeys.Split(' ');
        var (customerId, invoiceId) = await CreateAsync(invoice =>
        {
            foreach (var key in keys)
            {
                invoice.ExtendedData[key] = "4929-not-an-address";
            }

            invoice.ExtendedData["TaxProviderTransactionId"] = "tax-1";
        });

        await EraseAsync(customerId);

        var stored = await GetInvoiceAsync(invoiceId);
        stored.ExtendedData.Keys.Intersect(keys).ShouldBeEmpty();
        stored.ExtendedData.ShouldContainKey("TaxProviderTransactionId");
    }

    [Theory]
    [InlineData("cus_1", "cus_1")]
    [InlineData(null, "pm_1")]
    public async Task CardOfAPaymentOnHold_IsRemoved_AndIsOnTheListOfOutsideSystems(string? providerCustomerId, string expectedReference)
    {
        var paymentId = Guid.NewGuid();
        var customerJson = providerCustomerId == null ? "null" : $"\"{providerCustomerId}\"";
        var (customerId, invoiceId) = await CreateAsync(invoice =>
        {
            invoice.ExtendedData["HeldSubscriptionPaymentMethod"] =
                $"{{\"PaymentId\":\"{paymentId}\",\"ProviderMethodId\":\"pm_1\",\"ProviderCustomerId\":{customerJson}}}";
            _fixture.DbContext.Payments.Add(new Payment
            {
                Id = paymentId, InvoiceId = invoice.Id, Amount = 10m, CurrencyCode = "USD", PaymentProviderAlias = "stripe"
            });
        });

        var export = await _privacy.ExportCustomerDataAsync(new ExportCustomerDataParameters { CustomerId = customerId });
        export.ResultObject!.ExternalSystemsNotice.ShouldContain(e => e.Provider == "stripe" && e.ExternalReference == "External customer profile");

        var result = await EraseAsync(customerId);

        result.ExternalProcessorChecklist.ShouldContain(e =>
            e.Category == "Payment Gateway" && e.Provider == "stripe" && e.ExternalReference == expectedReference);
        (await GetInvoiceAsync(invoiceId)).ExtendedData.ShouldNotContainKey("HeldSubscriptionPaymentMethod");
    }

    [Theory]
    [InlineData("""{"HoldPlacedBy":"PostPurchase","Review":"erase.me@example.com"}""", """{"HoldPlacedBy":"PostPurchase"}""")]
    [InlineData("""{"HoldPlacedBy":"Erase Me"}""", null)]
    [InlineData("""{"HoldPlacedBy":"42"}""", null)]
    [InlineData("""{"Review":"erase.me@example.com"}""", null)]
    [InlineData("erase.me@example.com", null)]
    public async Task WhoPlacedAHold_IsKept_AndNothingElseNextToIt(string stored, string? expected)
    {
        var (customerId, invoiceId) = await CreateAsync(invoice =>
        {
            var order = invoice.Orders!.Single();
            order.Status = OrderStatus.OnHold;
            order.ProtectedExtendedDataJson = stored;
        });

        await EraseAsync(customerId);

        var order = (await GetInvoiceAsync(invoiceId)).Orders!.Single();
        order.ProtectedExtendedDataJson.ShouldBe(expected);
        OrderHoldState.IsTemporaryHold(order).ShouldBe(expected != null);
    }

    [Theory]
    [InlineData("0000000", "psp-0000000-91")]
    [InlineData("1234567", "ref 1234567")]
    [InlineData("+44 20 7946 0999", "tx442079460999001")]
    public async Task IdThatOnlyLooksLikeTheCustomersPhoneNumber_IsKept(string phone, string id)
    {
        var (customerId, invoiceId) = await CreateAsync(invoice =>
        {
            invoice.BillingAddress.Phone = phone;
            invoice.ExtendedData["TaxProviderTransactionId"] = id;
        });

        await EraseAsync(customerId);

        (await GetInvoiceAsync(invoiceId)).ExtendedData["TaxProviderTransactionId"].UnwrapJsonElement()!.ToString().ShouldBe(id);
    }

    [Fact]
    public async Task PhoneNumberInAKeptValue_IsRemoved()
    {
        var (customerId, invoiceId) = await CreateAsync(invoice =>
        {
            invoice.BillingAddress.Phone = "+44 20 7946 0999";
            invoice.ExtendedData["TaxProviderTransactionId"] = "call +44 20 7946 0999";
        });

        await EraseAsync(customerId);

        (await GetInvoiceAsync(invoiceId)).ExtendedData["TaxProviderTransactionId"].UnwrapJsonElement()!.ToString()!.ShouldNotContain("0999");
    }

    [Fact]
    public async Task ExportWithoutOperationalLogs_SaysThatOffersEmailsAndTheAuditTrailAreLeftOut()
    {
        var (customerId, _) = await CreateAsync(_ => { });

        var export = await _privacy.ExportCustomerDataAsync(
            new ExportCustomerDataParameters { CustomerId = customerId, IncludeOperationalLogs = false, IncludeInternalNotes = true });

        export.ResultObject!.UpsellEvents.ShouldBeEmpty();
        export.ResultObject.OmittedData.ShouldContain(o => o.RecordType == "Emails sent, offers seen and audit trail");
        (await _privacy.ExportCustomerDataAsync(
                new ExportCustomerDataParameters { CustomerId = customerId, IncludeOperationalLogs = true, IncludeInternalNotes = true }))
            .ResultObject!.OmittedData.ShouldNotContain(o => o.RecordType.Contains("offers seen"));
    }

    [Fact]
    public async Task PartOfAnExportThatFails_IsListedAsLeftOut()
    {
        var (customerId, _) = await CreateAsync(_ => { });
        var contributor = new Mock<IDsarExportContributor>();
        contributor.Setup(c => c.SectionKey).Returns("loyalty");
        contributor.Setup(c => c.CollectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Down"));
        var service = new CustomerPrivacyService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<ILogger<CustomerPrivacyService>>(),
            dsarContributors: [contributor.Object]);

        var export = await service.ExportCustomerDataAsync(new ExportCustomerDataParameters { CustomerId = customerId });

        export.ResultObject!.OmittedData.ShouldContain(o => o.RecordType == "loyalty" && o.Reason.Contains("could not be collected"));
    }

    private async Task<(Guid CustomerId, Guid InvoiceId)> CreateAsync(Action<Invoice> change)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email, "Erase", "Me");
        var invoice = builder.CreateInvoice(Email, 10m, customer);
        invoice.Orders = [builder.CreateOrder(invoice)];
        change(invoice);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (customer.Id, invoice.Id);
    }

    private async Task<CustomerErasureResultDto> EraseAsync(Guid customerId)
    {
        var erased = await _privacy.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerId, Reason = "GDPR", AllowEraseWithOpenOrders = true
        });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        return erased.ResultObject!;
    }

    private async Task<Invoice> GetInvoiceAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == id);
    }
}
