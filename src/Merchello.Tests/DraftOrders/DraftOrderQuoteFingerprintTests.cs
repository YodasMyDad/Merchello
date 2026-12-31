using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Locality.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A buyer who has a quote open has to look at it again when staff changed anything that decides its price, tax or
/// delivery, and only then.
/// </summary>
public class DraftOrderQuoteFingerprintTests
{
    private static readonly Dictionary<string, Action<DraftOrder>> _changes = new()
    {
        ["price"] = x => x.LineItems[0].UnitPrice = 11m,
        ["quantity"] = x => x.LineItems[0].Quantity = 3,
        ["tax rate"] = x => x.LineItems[0].TaxRate = 5m,
        ["tax group"] = x => x.LineItems[0].TaxGroupId = Guid.NewGuid(),
        ["warehouse"] = x => x.LineItems[0].WarehouseId = Guid.NewGuid(),
        ["exemption"] = x => x.TaxExempt = true,
        ["delivery charge"] = x => x.ShippingAmount = 6m,
        ["delivery option"] = x => x.SelectedShippingOptionId = Guid.NewGuid(),
        ["discount"] = x => x.DiscountAmount = 1m,
        ["delivery country"] = x => x.ShippingAddress.CountryCode = "DE",
        ["delivery region"] = x => x.ShippingAddress.CountyState.RegionCode = "NIR",
        ["billing country"] = x => x.BillingAddress.CountryCode = "DE",
        ["billing region"] = x => x.BillingAddress.CountyState.RegionCode = "NIR"
    };

    public static TheoryData<string> Changes => [.. _changes.Keys];

    [Theory]
    [MemberData(nameof(Changes))]
    public void ChangeOfPriceTaxOrDelivery_IsAnotherQuote(string what)
    {
        var draft = CreateDraft();
        var before = DraftOrderQuoteFingerprint.Compute(draft);
        DraftOrderQuoteFingerprint.Matches(before, draft).ShouldBeTrue();

        _changes[what](draft);

        DraftOrderQuoteFingerprint.Matches(before, draft).ShouldBeFalse();
    }

    [Fact]
    public void ChangeOfNameStreetOrPostcode_IsTheSameQuote()
    {
        var draft = CreateDraft();
        var before = DraftOrderQuoteFingerprint.Compute(draft);

        foreach (var address in new[] { draft.BillingAddress, draft.ShippingAddress })
        {
            (address.Name, address.AddressOne, address.PostalCode, address.CountryCode) = ("Someone Else", "2 Low Street", "M1 1AE", " gb ");
        }

        DraftOrderQuoteFingerprint.Matches(before, draft).ShouldBeTrue();
    }

    private static DraftOrder CreateDraft() => new()
    {
        Id = Guid.NewGuid(),
        CurrencyCode = "GBP",
        ShippingAmount = 5m,
        BillingAddress = CreateAddress(),
        ShippingAddress = CreateAddress(),
        LineItems =
        [
            new DraftOrderLineItem
            {
                Id = Guid.NewGuid(), Sku = "STAND", Name = "Stand", Quantity = 2, UnitPrice = 10m, TaxRate = 20m,
                TaxGroupId = Guid.NewGuid(), WarehouseId = Guid.NewGuid(), LineItemType = LineItemType.Custom
            }
        ]
    };

    private static Address CreateAddress() => new()
    {
        Name = "Test Buyer", AddressOne = "1 High Street", PostalCode = "SW1A 1AA", CountryCode = "GB", CountyState = new CountyState { RegionCode = "ENG" }
    };
}
