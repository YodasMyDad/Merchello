using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Locality.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

public class BillingAddressBoxTests
{
    [Theory]
    [InlineData("the same", true)]
    [InlineData("other capitals and spaces", true)]
    [InlineData("nothing", true)]
    [InlineData("only a country", true)]
    [InlineData("no name and phone", true)]
    [InlineData("another country", true)] // Chosen in the storefront, for the delivery address alone
    [InlineData("another region", true)]
    [InlineData("another street", false)]
    [InlineData("another flat", false)]
    [InlineData("another town", false)]
    [InlineData("another postcode", false)]
    [InlineData("another name", false)]
    [InlineData("another phone", false)]
    [InlineData("only a name", false)] // The shopper unticked the box and began to type
    public void BoxThatTheSessionTicks_FollowsTheBasket(string billing, bool expected) =>
        BillingAddressBox.IsTicked(new CheckoutSession(), CreateBilling(billing), CreateAddress()).ShouldBe(expected);

    [Fact]
    public void BoxThatTheShopperUnticked_StaysUnticked() =>
        BillingAddressBox.IsTicked(new CheckoutSession { ShippingSameAsBilling = false }, CreateAddress(), CreateAddress()).ShouldBeFalse();

    [Fact]
    public void OnlyABillingAddress_IsForDeliveryToo()
    {
        var basket = new Basket { BillingAddress = CreateAddress(), ShippingAddress = new Address { CountryCode = "FR" } };

        BillingAddressBox.IsTicked(new CheckoutSession(), basket.BillingAddress, basket.ShippingAddress).ShouldBeTrue();
        BillingAddressBox.UseDeliveryAddress(basket);

        basket.BillingAddress.AddressOne.ShouldBe("1 High Street");
        basket.BillingAddress.CountryCode.ShouldBe("FR");
    }

    [Fact]
    public void DeliveryAddress_IsCopiedWithoutTheEmailOfTheBuyer()
    {
        var basket = new Basket
        {
            BillingAddress = new Address { CountryCode = "GB", Email = "buyer@example.com", Phone = "0113" },
            ShippingAddress = CreateAddress()
        };
        basket.ShippingAddress.Email = "other@example.com";
        basket.ShippingAddress.Phone = null;

        BillingAddressBox.UseDeliveryAddress(basket);

        basket.BillingAddress.AddressOne.ShouldBe("1 High Street");
        basket.BillingAddress.PostalCode.ShouldBe("LS1 1AA");
        basket.BillingAddress.Email.ShouldBe("buyer@example.com");
        basket.BillingAddress.Phone.ShouldBe("0113", "the delivery address has none to replace it with");
        basket.BillingAddress.CountyState.ShouldNotBeSameAs(basket.ShippingAddress.CountyState);
    }

    [Fact]
    public void BuyerWithoutAnEmail_GetsTheOneOfTheDeliveryAddress()
    {
        var basket = new Basket { BillingAddress = new Address { CountryCode = "GB" }, ShippingAddress = CreateAddress() };
        basket.ShippingAddress.Email = "ann@example.com";

        BillingAddressBox.UseDeliveryAddress(basket);

        basket.BillingAddress.Email.ShouldBe("ann@example.com");
    }

    [Theory]
    [InlineData("nothing", false)]
    [InlineData("only a country", false)]
    [InlineData("only a name", true)]
    [InlineData("the same", true)]
    public void AnEstimate_IsNoAddress(string kind, bool expected) =>
        BillingAddressBox.HasAddress(CreateBilling(kind)).ShouldBe(expected);

    [Fact]
    public void AnEmail_DoesNotMakeAnotherAddress()
    {
        var billing = CreateAddress();
        billing.Email = "ann@example.com";
        var delivery = CreateAddress();
        delivery.Email = "bob@example.com";

        BillingAddressBox.IsAnotherAddress(billing, delivery).ShouldBeFalse();
    }

    private static Address? CreateBilling(string kind)
    {
        var address = CreateAddress();
        switch (kind)
        {
            case "nothing": return null;
            case "only a country": return new Address { CountryCode = "GB", Email = "ann@example.com" };
            case "only a name": return new Address { CountryCode = "GB", Name = "Ann Buyer" };
            case "other capitals and spaces": (address.AddressOne, address.TownCity) = ("1 HIGH street ", " leeds"); break;
            case "no name and phone": (address.Name, address.Phone) = (null, null); break;
            case "another country": (address.CountryCode, address.PostalCode) = ("FR", "75001"); break;
            case "another region": address.CountyState.RegionCode = "WLS"; break;
            case "another street": address.AddressOne = "9 Office Road"; break;
            case "another flat": address.AddressTwo = "Flat 2"; break;
            case "another town": address.TownCity = "York"; break;
            case "another postcode": address.PostalCode = "LS9 9ZZ"; break;
            case "another name": address.Name = "Bob Payer"; break;
            case "another phone": address.Phone = "0999"; break;
        }

        return address;
    }

    private static Address CreateAddress() => new()
    {
        Name = "Ann Buyer", AddressOne = "1 High Street", TownCity = "Leeds", PostalCode = "LS1 1AA", CountryCode = "GB",
        CountyState = new CountyState { RegionCode = "ENG" }, Phone = "0113"
    };
}
