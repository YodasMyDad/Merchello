using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Shipping.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Parcels without a tracking number can share the address of one tracking page, such as the carrier's own.
/// </summary>
public class OrderShipmentMatcherTests
{
    private const string Url = "https://carrier.example.com";

    private readonly LineItem _boot = Line("Boot", "BOOT");
    private readonly LineItem _lace = Line("Lace", "LACE");

    [Fact]
    public void ParcelWithOtherItems_DoesNotTakeAShipmentWithTheSameUrl()
    {
        var shipment = Shipment(_lace, day: 1);

        var matches = OrderShipmentMatcher.Match([Entry("BOOT", day: 1), Entry("LACE", day: 2)], [shipment], [_boot, _lace]);

        matches.ShouldNotBeNull();
        matches.ContainsKey(0).ShouldBeFalse("the parcel with the boot is not the shipment with the lace");
        matches[1].ShouldBe(shipment);
    }

    [Fact]
    public void ParcelsWithTheSameUrlAndOtherDates_AreToldApartByTheirItems()
    {
        var (boot, lace) = (Shipment(_boot, day: 1), Shipment(_lace, day: 2));

        var matches = OrderShipmentMatcher.Match([Entry("LACE", day: 11), Entry("BOOT", day: 12)], [boot, lace], [_boot, _lace]);

        matches.ShouldNotBeNull();
        (matches[0], matches[1]).ShouldBe((lace, boot));
    }

    private static LineItem Line(string name, string sku)
    {
        var line = LineItemFactory.CreateCustomLineItem(Guid.NewGuid(), name, sku, 5m, 0m, 1, true, 20m);
        line.LineItemType = LineItemType.Product;
        return line;
    }

    private static Shipment Shipment(LineItem line, int day) =>
        new() { TrackingUrl = Url, ShippedDate = new DateTime(2026, 10, day, 9, 0, 0, DateTimeKind.Utc), LineItems = [line] };

    private static DataSyncFulfillmentEntry Entry(string sku, int day) => new()
    {
        TrackingUrl = Url,
        FulfilledAtUtc = new DateTime(2026, 10, day, 9, 0, 0, DateTimeKind.Utc),
        Items = [new DataSyncFulfillmentLineItem { Sku = sku, Name = sku, Quantity = 1 }]
    };
}
