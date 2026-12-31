using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Locality.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The email address that the details of a guest came with, when the page saves them with another one.
/// </summary>
public class DetailsOwnerTests
{
    private const string Bob = "bob@example.com";
    private const string Ann = "ann@example.com";

    [Theory]
    [InlineData("the same")]
    [InlineData("other capitals and spaces")]
    [InlineData("another place")] // The page changes these for a price
    public void OnlyTheEmailChanged_IsOfWhoeverTypedIt(string kind) =>
        DetailsOwner.FindEmail(null, Both(Create(Bob)), Both(Create(Ann, kind))).ShouldBe(Bob);

    [Theory]
    [InlineData("another street")]
    [InlineData("another name")]
    [InlineData("another phone")]
    public void AddressChangedToo_IsOfTheShopper(string kind) =>
        DetailsOwner.FindEmail(new CheckoutSession { DetailsEmail = Bob }, Both(Create(Bob)), Both(Create(Ann, kind))).ShouldBe(Ann);

    /// <summary>The page saves the email address of the buyer first, and later the addresses with it.</summary>
    [Fact]
    public void EmailOfTheBuyerWasSavedFirst_IsFoundInTheDeliveryAddress() =>
        DetailsOwner.FindEmail(null, (Create(Ann), Create(Bob)), Both(Create(Ann))).ShouldBe(Bob);

    [Fact]
    public void SavedAgain_IsRemembered() =>
        DetailsOwner.FindEmail(new CheckoutSession { DetailsEmail = Bob }, Both(Create(Ann)), Both(Create(Ann))).ShouldBe(Bob);

    [Fact]
    public void SameEmail_IsOfTheShopper() =>
        DetailsOwner.FindEmail(new CheckoutSession(), Both(Create(Ann)), Both(Create(" ANN@example.com "))).ShouldBeEmpty();

    [Fact]
    public void FirstAddress_IsOfTheShopper() =>
        DetailsOwner.FindEmail(null, Both(new Address { CountryCode = "GB" }), Both(Create(Ann))).ShouldBe(Ann);

    /// <summary>The page can put the name and phone number in the address of the shop, which nobody typed.</summary>
    [Fact]
    public void AddressToCollectFrom_IsNotCounted()
    {
        var basket = new Basket { BillingAddress = Create(Bob), ShippingAddress = Create(Bob, "another street") };
        var before = DetailsOwner.Read(basket, isPickup: true);
        (basket.BillingAddress.Email, basket.ShippingAddress.Email, basket.ShippingAddress.Name) = (Ann, Ann, "Somebody");

        DetailsOwner.FindEmail(null, before, DetailsOwner.Read(basket, isPickup: true)).ShouldBe(Bob);
    }

    /// <summary>An order without delivery has the email address in the billing address only.</summary>
    [Fact]
    public void EmailSavedAlone_TheOneBeforeIsRemembered() =>
        DetailsOwner.FindEmail(null, new Basket { BillingAddress = Create(Bob), ShippingAddress = new Address() }, Ann).ShouldBe(Bob);

    /// <summary>Ticking the box copies an address that was there already.</summary>
    [Fact]
    public void AddressCopiedToTheOther_IsStillOfWhoeverTypedIt() =>
        DetailsOwner.FindEmail(null, (new Address { Email = Bob }, Create(Bob)), Both(Create(Ann))).ShouldBe(Bob);

    /// <summary>A note can be left without an address.</summary>
    [Fact]
    public void NoAddressYet_EmailIsRememberedToo() =>
        DetailsOwner.FindEmail(null, Both(new Address { Email = Bob }), Both(new Address { Email = Ann })).ShouldBe(Bob);

    private static (Address, Address) Both(Address address) => (address, BillingAddressBox.Copy(address));

    private static Address Create(string email, string kind = "the same")
    {
        var address = new Address
        {
            Name = "Bob Before", AddressOne = "13 Side Street", TownCity = "York", PostalCode = "YO1 1AA", CountryCode = "GB", Phone = "0190",
            Email = email, CountyState = new CountyState()
        };
        switch (kind)
        {
            case "other capitals and spaces": address.AddressOne = " 13 SIDE street"; break;
            case "another place": (address.PostalCode, address.CountryCode, address.CountyState.RegionCode) = ("75001", "FR", "IDF"); break;
            case "another street": address.AddressOne = "1 High Street"; break;
            case "another name": address.Name = "Ann Buyer"; break;
            case "another phone": address.Phone = "0999"; break;
        }

        return address;
    }
}
