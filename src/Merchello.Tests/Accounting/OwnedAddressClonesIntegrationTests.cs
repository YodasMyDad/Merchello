using Merchello.Core.Accounting.Factories;
using Merchello.Core.DraftOrders.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// BC-19 regression tests: EF Core 11 throws when the same owned entity instance is assigned
/// to two owned navigations (e.g. BillingAddress and ShippingAddress when "ship to billing address" is enabled).
/// </summary>
[Collection("Integration Tests")]
public class OwnedAddressClonesIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public OwnedAddressClonesIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task InvoiceFactory_And_DraftOrderFactory_ShipToBillingAddress_SameReferencePersistsCleanly()
    {
        var sharedAddress = new Address
        {
            Name = "Ada Lovelace",
            AddressOne = "12 St James's Square",
            TownCity = "London",
            CountyState = new CountyState { Name = "Greater London", RegionCode = "LDN" },
            PostalCode = "SW1Y 4LB",
            Country = "United Kingdom",
            CountryCode = "GB",
            Email = "ada@example.com"
        };

        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("ada@example.com");
        var basket = dataBuilder.CreateBasket(customer.Id);
        await dataBuilder.SaveChangesAsync();

        var invoiceFactory = _fixture.GetService<InvoiceFactory>();
        var invoice = invoiceFactory.CreateFromBasket(
            basket,
            invoiceNumber: "INV-BC19-001",
            billingAddress: sharedAddress,
            shippingAddress: sharedAddress,
            presentmentCurrency: "GBP",
            storeCurrency: "GBP",
            customerId: customer.Id);

        var draftFactory = new DraftOrderFactory();
        var draftOrder = draftFactory.Create(
            draftNumber: "DRF-BC19-001",
            currencyCode: "GBP",
            currencySymbol: "£",
            storeCurrencyCode: "GBP",
            customerId: customer.Id,
            customerEmail: sharedAddress.Email,
            billingAddress: sharedAddress,
            shippingAddress: sharedAddress,
            shippingSameAsBilling: true);

        ReferenceEquals(invoice.BillingAddress, invoice.ShippingAddress).ShouldBeFalse();
        ReferenceEquals(draftOrder.BillingAddress, draftOrder.ShippingAddress).ShouldBeFalse();

        using (var db = _fixture.CreateDbContext())
        {
            db.Invoices.Add(invoice);
            db.DraftOrders.Add(draftOrder);
            await db.SaveChangesAsync();
        }

        using (var verifyDb = _fixture.CreateDbContext())
        {
            var persistedInvoice = await verifyDb.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
            persistedInvoice.BillingAddress.PostalCode.ShouldBe("SW1Y 4LB");
            persistedInvoice.ShippingAddress.PostalCode.ShouldBe("SW1Y 4LB");

            var persistedDraft = await verifyDb.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == draftOrder.Id);
            persistedDraft.BillingAddress.PostalCode.ShouldBe("SW1Y 4LB");
            persistedDraft.ShippingAddress.PostalCode.ShouldBe("SW1Y 4LB");
        }
    }
}
