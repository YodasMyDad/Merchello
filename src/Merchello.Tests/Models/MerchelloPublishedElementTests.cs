using Merchello.Models;
using Merchello.Services;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Xunit;

namespace Merchello.Tests.Models;

/// <summary>
/// Regression tests for Umbraco 18 IPublishedElement implementations (GitHub Issue #92),
/// including culture/segment variant Element Type properties on <see cref="MerchelloPublishedElement"/>.
/// </summary>
public class MerchelloPublishedElementTests
{
    [Fact]
    public void MerchelloPublishedElement_SupportsInvariantAndVariantPropertyTypes()
    {
        var invariantType = CreatePropertyTypeMock("skuLabel", ContentVariation.Nothing);
        var cultureVariantType = CreatePropertyTypeMock("marketingTitle", ContentVariation.Culture);
        var segmentVariantType = CreatePropertyTypeMock("vipBadge", ContentVariation.Segment);
        var combinedVariantType = CreatePropertyTypeMock("localizedBanner", ContentVariation.CultureAndSegment);

        var contentTypeMock = new Mock<IPublishedContentType>();
        contentTypeMock.SetupGet(x => x.Alias).Returns("productDetails");
        contentTypeMock.SetupGet(x => x.PropertyTypes).Returns(
        [
            invariantType.Object,
            cultureVariantType.Object,
            segmentVariantType.Object,
            combinedVariantType.Object
        ]);

        var key = Guid.NewGuid();
        var values = new Dictionary<string, object?>
        {
            ["skuLabel"] = "SKU-100",
            ["marketingTitle"] = "Merchello Tee",
            ["vipBadge"] = "Limited",
            ["localizedBanner"] = "Sale"
        };

        var element = new MerchelloPublishedElement(contentTypeMock.Object, key, values, previewing: false);

        element.Key.ShouldBe(key);
        element.Id.ShouldBe(0);
        element.ItemType.ShouldBe(PublishedItemType.Element);
        element.IsPublished().ShouldBeTrue();
        element.IsDraft().ShouldBeFalse();
        element.Properties.Count().ShouldBe(4);

        element.GetProperty("skuLabel")!.GetValue().ShouldBe("SKU-100");
        element.GetProperty("marketingTitle")!.HasValue("en-US").ShouldBeTrue();
        element.GetProperty("marketingTitle")!.GetValue("en-US").ShouldBe("Merchello Tee");
        element.GetProperty("marketingTitle")!.GetSourceValue("en-US").ShouldBe("Merchello Tee");
        element.GetProperty("marketingTitle")!.GetDeliveryApiValue(expanding: false, culture: "en-US").ShouldBe("Merchello Tee");
        element.GetProperty("vipBadge")!.GetValue(segment: "vip").ShouldBe("Limited");
        element.GetProperty("localizedBanner")!.GetValue("en-GB", "vip").ShouldBe("Sale");
    }

    [Fact]
    public void MinimalPublishedElement_ImplementsAllUmbraco18IPublishedElementMembers()
    {
        var element = new MinimalPublishedElement();
        IPublishedElement iface = element;

        iface.Id.ShouldBe(0);
        iface.Name.ShouldBe(string.Empty);
        iface.SortOrder.ShouldBe(0);
        iface.CreatorId.ShouldBe(-1);
        iface.WriterId.ShouldBe(-1);
        iface.CreateDate.ShouldBe(DateTime.MinValue);
        iface.UpdateDate.ShouldBe(DateTime.MinValue);
        iface.Cultures.ShouldBeEmpty();
        iface.ItemType.ShouldBe(PublishedItemType.Element);
        iface.IsDraft().ShouldBeFalse();
        iface.IsPublished().ShouldBeTrue();
        iface.Properties.ShouldBeEmpty();
        iface.GetProperty("anything").ShouldBeNull();
    }

    private static Mock<IPublishedPropertyType> CreatePropertyTypeMock(string alias, ContentVariation variations)
    {
        var mock = new Mock<IPublishedPropertyType>();
        mock.SetupGet(x => x.Alias).Returns(alias);
        mock.SetupGet(x => x.Variations).Returns(variations);
        mock.SetupGet(x => x.CacheLevel).Returns(PropertyCacheLevel.Element);
        mock.SetupGet(x => x.DeliveryApiCacheLevel).Returns(PropertyCacheLevel.Element);
        mock.SetupGet(x => x.DeliveryApiCacheLevelForExpansion).Returns(PropertyCacheLevel.Element);
        mock.Setup(x => x.IsValue(It.IsAny<object?>(), It.IsAny<PropertyValueLevel>()))
            .Returns((object? value, PropertyValueLevel _) => value is not null && !string.IsNullOrEmpty(value.ToString()));
        mock.Setup(x => x.ConvertSourceToInter(It.IsAny<IPublishedElement>(), It.IsAny<object?>(), It.IsAny<bool>()))
            .Returns((IPublishedElement _, object? source, bool _) => source);
        mock.Setup(x => x.ConvertInterToObject(It.IsAny<IPublishedElement>(), It.IsAny<PropertyCacheLevel>(), It.IsAny<object?>(), It.IsAny<bool>()))
            .Returns((IPublishedElement _, PropertyCacheLevel _, object? inter, bool _) => inter);
        mock.Setup(x => x.ConvertInterToDeliveryApiObject(It.IsAny<IPublishedElement>(), It.IsAny<PropertyCacheLevel>(), It.IsAny<object?>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns((IPublishedElement _, PropertyCacheLevel _, object? inter, bool _, bool _) => inter);
        return mock;
    }
}
