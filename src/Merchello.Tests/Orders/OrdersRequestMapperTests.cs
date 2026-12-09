using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Orders;

public class OrdersRequestMapperTests
{
    private readonly OrdersRequestMapper _mapper = new();

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT:alert(1)")]
    [InlineData("  javascript:alert(1)  ")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("//evil.example.com/track")]
    [InlineData("not-a-valid-url")]
    public void MapCreateShipmentParameters_UnsafeTrackingUrl_SanitizesToNull(string unsafeUrl)
    {
        var orderId = Guid.NewGuid();
        var request = new CreateShipmentDto
        {
            LineItems = new Dictionary<Guid, int> { { Guid.NewGuid(), 1 } },
            Carrier = "UPS",
            TrackingNumber = "1Z999",
            TrackingUrl = unsafeUrl
        };

        var result = _mapper.MapCreateShipmentParameters(orderId, request);

        result.TrackingUrl.ShouldBeNull();
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("file:///C:/Windows/win.ini")]
    public void MapUpdateShipmentParameters_UnsafeTrackingUrl_SanitizesToNull(string unsafeUrl)
    {
        var shipmentId = Guid.NewGuid();
        var request = new UpdateShipmentDto
        {
            Carrier = "UPS",
            TrackingNumber = "1Z999",
            TrackingUrl = unsafeUrl
        };

        var result = _mapper.MapUpdateShipmentParameters(shipmentId, request);

        result.TrackingUrl.ShouldBeNull();
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    public void MapUpdateShipmentStatusParameters_UnsafeTrackingUrl_SanitizesToNull(string unsafeUrl)
    {
        var shipmentId = Guid.NewGuid();
        var request = new UpdateShipmentStatusDto
        {
            NewStatus = ShipmentStatus.Shipped,
            Carrier = "UPS",
            TrackingNumber = "1Z999",
            TrackingUrl = unsafeUrl
        };

        var result = _mapper.MapUpdateShipmentStatusParameters(shipmentId, request);

        result.TrackingUrl.ShouldBeNull();
    }

    [Theory]
    [InlineData("https://track.ups.com/1Z999", "https://track.ups.com/1Z999")]
    [InlineData("http://track.example.com/track?id=42", "http://track.example.com/track?id=42")]
    [InlineData("  https://track.dhl.com/ABC123  ", "https://track.dhl.com/ABC123")]
    public void MapShipmentParameters_ValidHttpOrHttpsTrackingUrl_PreservesTrimmedUrl(string inputUrl, string expectedUrl)
    {
        var id = Guid.NewGuid();

        var createResult = _mapper.MapCreateShipmentParameters(id, new CreateShipmentDto
        {
            LineItems = new Dictionary<Guid, int> { { Guid.NewGuid(), 1 } },
            TrackingUrl = inputUrl
        });
        var updateResult = _mapper.MapUpdateShipmentParameters(id, new UpdateShipmentDto
        {
            TrackingUrl = inputUrl
        });
        var statusResult = _mapper.MapUpdateShipmentStatusParameters(id, new UpdateShipmentStatusDto
        {
            NewStatus = ShipmentStatus.Shipped,
            TrackingUrl = inputUrl
        });

        createResult.TrackingUrl.ShouldBe(expectedUrl);
        updateResult.TrackingUrl.ShouldBe(expectedUrl);
        statusResult.TrackingUrl.ShouldBe(expectedUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void MapShipmentParameters_EmptyTrackingUrl_ClearsOnUpdateAndNullsOnCreate(string emptyUrl)
    {
        var id = Guid.NewGuid();

        var createResult = _mapper.MapCreateShipmentParameters(id, new CreateShipmentDto
        {
            LineItems = new Dictionary<Guid, int> { { Guid.NewGuid(), 1 } },
            TrackingUrl = emptyUrl
        });
        var updateResult = _mapper.MapUpdateShipmentParameters(id, new UpdateShipmentDto
        {
            TrackingUrl = emptyUrl
        });
        var statusResult = _mapper.MapUpdateShipmentStatusParameters(id, new UpdateShipmentStatusDto
        {
            NewStatus = ShipmentStatus.Shipped,
            TrackingUrl = emptyUrl
        });

        createResult.TrackingUrl.ShouldBeNull();
        updateResult.TrackingUrl.ShouldBe(string.Empty);
        statusResult.TrackingUrl.ShouldBe(string.Empty);
    }

    [Fact]
    public void MapShipmentParameters_NullTrackingUrl_PreservesNull()
    {
        var id = Guid.NewGuid();

        _mapper.MapCreateShipmentParameters(id, new CreateShipmentDto { TrackingUrl = null }).TrackingUrl.ShouldBeNull();
        _mapper.MapUpdateShipmentParameters(id, new UpdateShipmentDto { TrackingUrl = null }).TrackingUrl.ShouldBeNull();
        _mapper.MapUpdateShipmentStatusParameters(id, new UpdateShipmentStatusDto
        {
            NewStatus = ShipmentStatus.Shipped,
            TrackingUrl = null
        }).TrackingUrl.ShouldBeNull();
    }
}
