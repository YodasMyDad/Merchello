using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// The agent decides when its buyer hears of a checkout. The shop does not count it as an abandoned one.
/// </summary>
[Collection("Integration Tests")]
public class UcpAbandonedCheckoutTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    [Fact]
    public async Task CheckoutOfAnAgent_IsNotTracked()
    {
        var id = Guid.Parse((await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>());
        await using var db = Fixture.CreateDbContext();
        (await db.AbandonedCheckouts.CountAsync()).ShouldBe(0, "after the requests of the agent");

        var saved = await SaveAddressAsync(id);

        saved.ShouldBeTrue();
        (await db.AbandonedCheckouts.CountAsync()).ShouldBe(0, "after the buyer filled in the shop's checkout page");
    }

    [Fact]
    public async Task CheckoutOfAShopper_IsTracked()
    {
        var builder = Fixture.CreateDataBuilder();
        var product = await SeedProductAsync();
        var basket = builder.CreateBasket();
        basket.LineItems.Add(builder.CreateBasketLineItem(product));
        await using var db = Fixture.CreateDbContext();
        db.Baskets.Add(basket);
        await db.SaveChangesAsync();

        (await SaveAddressAsync(basket.Id)).ShouldBeTrue();

        (await db.AbandonedCheckouts.CountAsync()).ShouldBe(1);
    }

    /// <summary>What the checkout page does when the buyer fills in an email and address.</summary>
    private async Task<bool> SaveAddressAsync(Guid basketId)
    {
        Fixture.MockHttpContext.ClearSession();
        var service = Fixture.GetService<ICheckoutService>();
        var basket = await service.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId });
        var address = new AddressDto
        {
            Name = "Jane Doe", AddressOne = "123 Main St", TownCity = "New York", PostalCode = "10001", CountryCode = "US",
            CountyState = "New York", RegionCode = "NY", Phone = "+12125550100", Email = "jane@example.com"
        };
        var result = await service.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket!, Email = "jane@example.com", BillingAddress = address, ShippingAddress = address, ShippingSameAsBilling = true
        });
        return result.Success;
    }
}
