using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP2;

[Collection("Integration Tests")]
public class CustomerAccountPortalTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public CustomerAccountPortalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CustomerAddressService_CrudAndDefaultClearingAndIdorProtectionWork()
    {
        var addressService = _fixture.GetService<ICustomerAddressService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var alice = dataBuilder.CreateCustomer("alice@example.com");
        var bob = dataBuilder.CreateCustomer("bob@example.com");
        await dataBuilder.SaveChangesAsync();

        var create1 = await addressService.CreateAsync(alice.Id, new CreateCustomerAddressDto
        {
            Label = "Home",
            AddressType = AddressType.Both,
            IsDefault = true,
            Name = "Alice Smith",
            AddressOne = "1 Main St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US"
        });
        create1.Success.ShouldBeTrue();
        var addr1 = create1.ResultObject!;
        addr1.IsDefault.ShouldBeTrue();
        addr1.AddressTypeLabel.ShouldBe(nameof(AddressType.Both));
        addr1.DateUpdated.ShouldNotBe(default);

        // Creating a second default Shipping address clears the overlapping default on addr1
        var create2 = await addressService.CreateAsync(alice.Id, new CreateCustomerAddressDto
        {
            Label = "Work",
            AddressType = AddressType.Shipping,
            IsDefault = true,
            Name = "Alice Smith",
            AddressOne = "2 Office Way",
            TownCity = "Austin",
            PostalCode = "78702",
            CountryCode = "US"
        });
        create2.Success.ShouldBeTrue();
        var addr2 = create2.ResultObject!;

        var allAlice = await addressService.GetByCustomerIdAsync(alice.Id);
        allAlice.Count.ShouldBe(2);
        allAlice.Single(a => a.Id == addr1.Id).IsDefault.ShouldBeFalse();
        allAlice.Single(a => a.Id == addr2.Id).IsDefault.ShouldBeTrue();

        // IDOR check: Bob cannot read, update, set default, or delete Alice's address
        (await addressService.GetByIdAsync(bob.Id, addr1.Id)).ShouldBeNull();
        (await addressService.UpdateAsync(bob.Id, addr1.Id, new UpdateCustomerAddressDto { AddressOne = "Hacked" })).Success.ShouldBeFalse();
        (await addressService.SetDefaultAsync(bob.Id, addr1.Id)).Success.ShouldBeFalse();
        (await addressService.DeleteAsync(bob.Id, addr1.Id)).ShouldBeFalse();

        // Alice updates & deletes her own address cleanly
        var updateRes = await addressService.UpdateAsync(alice.Id, addr1.Id, new UpdateCustomerAddressDto
        {
            Label = "Home Updated",
            AddressOne = "99 Elm St",
            TownCity = "Austin",
            PostalCode = "78701",
            CountryCode = "US",
            AddressType = AddressType.Both,
            IsDefault = true
        });
        updateRes.Success.ShouldBeTrue();
        updateRes.ResultObject!.Label.ShouldBe("Home Updated");

        var deleteRes = await addressService.DeleteAsync(alice.Id, addr2.Id);
        deleteRes.ShouldBeTrue();
        (await addressService.GetByCustomerIdAsync(alice.Id)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task CustomerAccountService_ProfileOrderHistoryIdorAndGiftCardsWork()
    {
        var accountService = _fixture.GetService<ICustomerAccountService>();
        var giftCardService = _fixture.GetService<IGiftCardService>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var alice = dataBuilder.CreateCustomer("portal-alice@example.com");
        var bob = dataBuilder.CreateCustomer("portal-bob@example.com");
        var aliceInvoice = dataBuilder.CreateInvoice(alice.Email, total: 120m, customer: alice);
        dataBuilder.CreateOrder(aliceInvoice, warehouse, shippingOption);
        var bobInvoice = dataBuilder.CreateInvoice(bob.Email, total: 55m, customer: bob);
        dataBuilder.CreateOrder(bobInvoice, warehouse, shippingOption);
        await dataBuilder.SaveChangesAsync();

        await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 40m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            IssuedToCustomerId = alice.Id,
            RecipientEmail = alice.Email
        });

        // Profile update
        var updatedProfile = await accountService.UpdateProfileAsync(alice.Id, new UpdateCustomerProfileDto
        {
            FirstName = "Alice",
            LastName = "Wonder",
            AcceptsMarketing = true
        });
        updatedProfile.Success.ShouldBeTrue();
        updatedProfile.ResultObject!.FirstName.ShouldBe("Alice");
        updatedProfile.ResultObject.AcceptsMarketing.ShouldBeTrue();

        // Order history strictly scoped to Alice
        var history = await accountService.GetOrderHistoryAsync(alice.Id, page: 1, pageSize: 10);
        history.TotalOrders.ShouldBe(1);
        history.Orders.Single().Id.ShouldBe(aliceInvoice.Id);

        // Alice can inspect her own order, NOT Bob's (IDOR protection)
        (await accountService.GetOrderDetailAsync(alice.Id, aliceInvoice.Id)).ShouldNotBeNull();
        (await accountService.GetOrderDetailAsync(alice.Id, bobInvoice.Id)).ShouldBeNull();

        // Gift cards scoped to Alice with masked code
        var cards = await accountService.GetGiftCardsAsync(alice.Id, alice.Email);
        cards.Count.ShouldBe(1);
        cards[0].MaskedCode.ShouldContain("****");
        cards[0].CurrentBalance.ShouldBe(40m);
    }
}
