using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Tests.Checkout.Services;
using Merchello.Tests.Customers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// The searches of an export, an erasure and a delete, and the clean-up of old carts, on the other database.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerCustomerPrivacyTests(SqlServerFixture server)
{
    [SqlServerFact]
    public async Task ExportErasureAndDelete_LeaveOtherCustomersAlone()
    {
        await new OtherCustomersAddressTests(server.Services).Export_HoldsNothingOfTheOtherCustomer(isEmailOnOrder: true);
        await new OtherCustomersAddressTests(server.Services).Erasure_LeavesTheOtherCustomersRecordsAlone(isEmailOnOrder: true);
        await new OtherCustomersAddressTests(server.Services).HardDelete_LeavesTheOtherCustomersRecordsAlone();
        await new OtherCustomersAddressTests(server.Services).OwnAddressInTheOtherCustomersRecords_IsTakenOut_AndTheRestStays(isErasure: true);
        await new OtherCustomersAddressTests(server.Services).SharedAddressWithoutAccount_DoesNotReachTheOtherCustomersRecords();
    }

    [SqlServerFact]
    public async Task CartEmailOptOut_StaysWhenTheCartGoes()
    {
        await new CartEmailOptOutTests(server.Services).Purge_KeepsTheOptOut_AndNothingElseOfTheCart(AbandonedCheckoutStatus.Expired);
        await new CartEmailOptOutTests(server.Services).CartThatIsOrderedOrEmptied_KeepsTheOptOut(isOrdered: true);
        await new CartEmailOptOutTests(server.Services).CartThatIsOrderedOrEmptied_KeepsTheOptOut(isOrdered: false);
    }

    /// <summary>SQL Server finds jo@strasse.example when it looks for jo@straße.example. They are two people.</summary>
    [SqlServerFact]
    public async Task Erasure_LeavesGuestRecordsOfALookAlikeAddressAlone()
    {
        const string lookAlike = "jo@strasse.example";
        var fixture = server.ResetServices();
        var customer = fixture.CreateDataBuilder().CreateCustomer("jo@straße.example", "Jo", "Bloggs");
        fixture.DbContext.Add(new GiftCard { Code = "GC-OTHER", RecipientEmail = lookAlike, RecipientName = "Somebody else" });
        fixture.DbContext.Add(new AbandonedCheckout { Email = lookAlike, CustomerName = "Somebody else", Status = AbandonedCheckoutStatus.Abandoned });
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        (await fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(
            new EraseCustomerParameters { CustomerId = customer.Id, Reason = "Asked for" })).Success.ShouldBeTrue();

        await using var db = fixture.CreateDbContext();
        (await db.GiftCards.SingleAsync()).RecipientEmail.ShouldBe(lookAlike);
        (await db.AbandonedCheckouts.SingleAsync()).Email.ShouldBe(lookAlike);
    }
}
