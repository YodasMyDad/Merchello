using System.Text.Json.Nodes;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An agent enters what the checkout page asks of a shopper, and the session says what is missing.
/// </summary>
[Collection("Integration Tests")]
public class UcpRequiredFieldsTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    private const string Destination = "$.fulfillment.methods[0].destinations[0]";

    [Theory]
    [InlineData("phone", "$.buyer.phone_number")]
    [InlineData("street", Destination + ".street_address")]
    [InlineData("city", Destination + ".address_locality")]
    [InlineData("postal code", Destination + ".postal_code")]
    public async Task FieldThatTheAgentLeftOut_IsNamed_AndNothingIsCharged(string field, string path)
    {
        var product = await SeedProductAsync();
        var session = await CreateAsync(product, change: request => Clear(request, field));
        var id = session["id"]!.GetValue<string>();

        var completed = Json(await CompleteAsync(id, "plain"));

        foreach (var answer in new[] { session, completed })
        {
            answer["status"]!.GetValue<string>().ShouldBe("incomplete");
            var message = answer["messages"]!.AsArray().ShouldHaveSingleItem()!;
            message["code"]!.GetValue<string>().ShouldBe("missing");
            message["path"]!.GetValue<string>().ShouldBe(path);
            message["severity"]!.GetValue<string>().ShouldBe("recoverable");
        }

        Charges.ShouldBeEmpty();

        // The agent fills it in and pays.
        var complete = await CreateRequestAsync(product);
        Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { Buyer = complete.Buyer, Fulfillment = complete.Fulfillment }, Agent));
        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
    }

    [Fact]
    public async Task PhoneThatTheShopDoesNotRequire_MayBeLeftOut()
    {
        CheckoutSettings.BillingPhoneRequired = false;
        var session = await CreateAsync(await SeedProductAsync(), change: request => Clear(request, "phone"));

        session["status"]!.GetValue<string>().ShouldBe("ready_for_complete");
        Json(await CompleteAsync(session["id"]!.GetValue<string>(), "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
    }

    [Fact]
    public async Task CompanyThatTheShopRequires_IsAskedOfTheBuyer()
    {
        CheckoutSettings.CompanyFieldMode = CheckoutFieldRequirement.Required;
        var session = await CreateAsync(await SeedProductAsync());

        var completed = Json(await CompleteAsync(session["id"]!.GetValue<string>(), "plain"));

        completed["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        completed["messages"]!.AsArray().ShouldHaveSingleItem()!["content"]!.GetValue<string>().ShouldContain("company", Case.Insensitive);
        ShouldBeAWorkingLink(completed["continue_url"]?.GetValue<string>());
        Charges.ShouldBeEmpty();
    }

    [Fact]
    public async Task BillingAddressOfItsOwn_IsCheckedToo()
    {
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        var payment = Payment("plain");
        payment.Instruments![0].BillingAddress = Address("9 Bill St", "Albany", "");

        var completed = Json(await Adapter.CompleteSessionAsync(id, new UcpCompleteSessionRequestDto { Payment = payment }, Agent));

        completed["status"]!.GetValue<string>().ShouldBe("incomplete");
        completed["messages"]!.AsArray().ShouldHaveSingleItem()!["path"]!.GetValue<string>()
            .ShouldBe("$.payment.instruments[0].billing_address.postal_code");
        Charges.ShouldBeEmpty();
    }

    [Fact]
    public async Task DigitalOrder_NeedsABillingAddress_ButNoDelivery()
    {
        var session = Json(await Adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = Currency,
            LineItems = [Line(await SeedProductAsync(isDigital: true))],
            Buyer = new UcpBuyerInfoDto { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com", PhoneNumber = "+12125550100" }
        }, Agent));

        var paths = session["messages"]!.AsArray().Select(m => m!["path"]?.GetValue<string>()).ToList();
        paths.ShouldContain("$.payment.instruments[0].billing_address.street_address");
        paths.ShouldNotContain(p => p != null && p.StartsWith("$.fulfillment", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedDestination_IsAlsoTheBillingAddress_UnlessTheAgentGaveOne(bool hasOwnBillingAddress)
    {
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        if (hasOwnBillingAddress)
        {
            var payment = Payment("plain");
            payment.Instruments![0].BillingAddress = Address("9 Bill St", "Albany", "12207");
            Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { Payment = payment }, Agent));
        }

        await SelectDeliveryAsync(Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto
        {
            Fulfillment = new UcpFulfillmentRequestDto
            {
                Methods =
                [
                    new UcpFulfillmentMethodRequestDto
                    {
                        Type = "shipping",
                        SelectedDestinationId = "work",
                        Destinations =
                        [
                            new UcpFulfillmentDestinationDto
                            {
                                Id = "work", FirstName = "Jane", LastName = "Doe", StreetAddress = "7 Office Rd",
                                AddressLocality = "Buffalo", AddressRegion = "NY", PostalCode = "14201", AddressCountry = "US"
                            }
                        ]
                    }
                ]
            }
        }, Agent)));
        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");

        await using var db = Fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync();
        invoice.ShippingAddress.AddressOne.ShouldBe("7 Office Rd");
        invoice.BillingAddress.AddressOne.ShouldBe(hasOwnBillingAddress ? "9 Bill St" : "7 Office Rd");
        invoice.BillingAddress.TownCity.ShouldBe(hasOwnBillingAddress ? "Albany" : "Buffalo");
    }

    private static UcpAddressDto Address(string street, string city, string postalCode) => new()
    {
        FirstName = "Jane", LastName = "Doe", StreetAddress = street, AddressLocality = city,
        AddressRegion = "NY", PostalCode = postalCode, AddressCountry = "US"
    };

    /// <summary>The request of <see cref="UcpAgentTestBase.CreateAsync"/> with every field.</summary>
    private async Task<UcpCreateSessionRequestDto> CreateRequestAsync(Core.Products.Models.Product product)
    {
        UcpCreateSessionRequestDto? complete = null;
        await CreateAsync(product, change: request => complete = request);
        return complete!;
    }

    private static void Clear(UcpCreateSessionRequestDto request, string field)
    {
        var destination = request.Fulfillment!.Methods![0].Destinations![0];
        switch (field)
        {
            case "phone": request.Buyer!.PhoneNumber = null; break;
            case "street": destination.StreetAddress = null; break;
            case "city": destination.AddressLocality = null; break;
            default: destination.PostalCode = null; break;
        }
    }
}
