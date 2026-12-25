using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;
using Merchello.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The fingerprint holds what the shopper pays for. What Merchello makes again while the order stays the same is not in it.
/// </summary>
public class CheckoutPaymentStateFingerprintTests
{
    private static readonly Guid GroupId = Guid.NewGuid();
    private static readonly Guid ProductId = Guid.NewGuid();
    private static readonly Guid DiscountId = Guid.NewGuid();

    private static readonly Dictionary<string, Action<Basket, CheckoutSession>> Same = new()
    {
        ["nothing"] = (_, _) => { },
        ["discount line made again"] = (basket, _) => (Discount(basket).Id, Discount(basket).Sku) = (Guid.NewGuid(), $"DISCOUNT-{Guid.NewGuid():N}"),
        ["other line order"] = (basket, _) => basket.LineItems.Reverse(),
        ["saved again"] = (basket, _) => (basket.DateUpdated, basket.ConcurrencyStamp) = (DateTime.UtcNow.AddMinutes(5), Guid.NewGuid().ToString()),
        ["more decimals"] = (basket, _) => basket.Tax = 20.0000m,
        ["protected data"] = (basket, _) => basket.ProtectedExtendedDataJson = "anything",
        ["corrected street"] = (_, session) => session.ShippingAddress.AddressOne = "2 High Street",
        ["postcode in small letters"] = (_, session) => session.ShippingAddress.PostalCode = "sw1a 1aa "
    };

    private static readonly Dictionary<string, Action<Basket, CheckoutSession>> Changed = new()
    {
        ["quantity"] = (basket, _) => basket.LineItems[0].Quantity++,
        ["price"] = (basket, _) => basket.LineItems[0].Amount += 0.01m,
        ["fixed price in the shopper's currency"] = (basket, _) => basket.LineItems[0].PresentmentUnitPriceOverride = 9.99m,
        ["other item"] = (basket, _) => basket.LineItems[0].Sku = "LAMP-BLUE",
        ["discount amount"] = (basket, _) => Discount(basket).Amount = -11m,
        ["other discount for the same amount"] = (basket, _) => Discount(basket).ExtendedData[Constants.ExtendedDataKeys.DiscountId] = Guid.NewGuid().ToString(),
        ["discount on an item"] = (basket, _) => Discount(basket).DependantLineItemSku = "LAMP",
        ["no discount"] = (basket, _) => basket.LineItems.Remove(Discount(basket)),
        ["delivery cost"] = (basket, _) => basket.Shipping += 1m,
        ["payment fee"] = (basket, _) => basket.PaymentFee = 1m,
        ["total"] = (basket, _) => basket.Total += 0.01m,
        ["currency"] = (basket, _) => basket.Currency = "EUR",
        ["delivery choice"] = (_, session) => session.SelectedShippingOptions[GroupId] = "so:other",
        ["delivery date"] = (_, session) => session.SelectedDeliveryDates[GroupId] = new DateTime(2030, 1, 2),
        ["postcode"] = (_, session) => session.ShippingAddress.PostalCode = "M1 1AE",
        ["country of the bill"] = (_, session) => session.BillingAddress.CountryCode = "FR",
        ["collected"] = (_, session) => session.FulfillmentMode = "pickup"
    };

    public static TheoryData<string> SameOrders => [.. Same.Keys];

    public static TheoryData<string> ChangedOrders => [.. Changed.Keys];

    [Theory]
    [MemberData(nameof(SameOrders))]
    public void SameOrder_KeepsTheFingerprint(string change) =>
        Create(Same[change]).ShouldBe(Create((_, _) => { }));

    [Theory]
    [MemberData(nameof(ChangedOrders))]
    public void ChangedOrder_GetsAnotherFingerprint(string change) =>
        Create(Changed[change]).ShouldNotBe(Create((_, _) => { }));

    [Fact]
    public void GiftCards_CountByCardAndAmount_NotByOrder()
    {
        CheckoutGiftCardHelper.GiftCardCoverage first = new(Guid.NewGuid(), 5m), second = new(Guid.NewGuid(), 7m);

        Hash(second, first).ShouldBe(Hash(first, second));
        Hash(first).ShouldNotBe(Hash(first, second));
        Hash(first with { Amount = 6m }, second).ShouldNotBe(Hash(first, second));

        static string Hash(params CheckoutGiftCardHelper.GiftCardCoverage[] cards) => CheckoutPaymentStateFingerprint.Create("session", "order", cards);
    }

    private static string Create(Action<Basket, CheckoutSession> change)
    {
        var basket = new Basket
        {
            Currency = "GBP",
            SubTotal = 110m,
            Discount = 10m,
            Tax = 20m,
            Shipping = 5m,
            Total = 125m,
            LineItems =
            [
                new LineItem { Id = Guid.NewGuid(), LineItemType = LineItemType.Product, ProductId = ProductId, Sku = "LAMP", Quantity = 2, Amount = 55m },
                new LineItem
                {
                    Id = Guid.NewGuid(), LineItemType = LineItemType.Discount, Sku = $"DISCOUNT-{Guid.NewGuid():N}", Quantity = 1, Amount = -10m,
                    ExtendedData = new Dictionary<string, object> { [Constants.ExtendedDataKeys.DiscountId] = DiscountId.ToString() }
                }
            ]
        };
        var session = new CheckoutSession
        {
            ShippingAddress = new Address { Email = "a@example.com", AddressOne = "1 High Street", CountryCode = "GB", PostalCode = "SW1A 1AA" },
            BillingAddress = new Address { Email = "a@example.com", CountryCode = "GB", PostalCode = "SW1A 1AA" },
            SelectedShippingOptions = new Dictionary<Guid, string> { [GroupId] = "so:standard" }
        };
        change(basket, session);
        return CheckoutPaymentStateFingerprint.Create("session", CheckoutPaymentStateFingerprint.DescribeOrder(basket, session), []);
    }

    private static LineItem Discount(Basket basket) => basket.LineItems.Single(li => li.LineItemType == LineItemType.Discount);
}
