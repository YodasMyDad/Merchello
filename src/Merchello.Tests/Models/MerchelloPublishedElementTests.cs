using Merchello.Factories;
using Merchello.Models;
using Merchello.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Editors;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Services;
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
        ((IPublishedElement)element).OwningContentId.ShouldBeNull();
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
        iface.OwningContentId.ShouldBeNull();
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

    [Fact]
    public void MerchelloPublishedElementFactory_HandlesUmbraco19SplitSingleEditors()
    {
        var elementKey = Guid.NewGuid();
        var contentTypeKey = Guid.NewGuid();

        var singleDropdownProp = CreateEditorPropertyTypeMock("singleDropdown", Constants.PropertyEditors.Aliases.SingleDropDown);
        var singleMediaProp = CreateEditorPropertyTypeMock("singleMedia", Constants.PropertyEditors.Aliases.SingleMediaPicker);
        var singleUrlProp = CreateEditorPropertyTypeMock("singleUrl", Constants.PropertyEditors.Aliases.SingleUrlPicker);

        var publishedContentType = new Mock<IPublishedContentType>();
        publishedContentType.SetupGet(x => x.Alias).Returns("productDetails");
        publishedContentType.SetupGet(x => x.Key).Returns(contentTypeKey);
        publishedContentType.SetupGet(x => x.PropertyTypes).Returns(
        [
            singleDropdownProp.Object,
            singleMediaProp.Object,
            singleUrlProp.Object
        ]);

        var contentType = new Mock<IContentType>();
        contentType.SetupGet(x => x.IsElement).Returns(true);
        contentType.SetupGet(x => x.Key).Returns(contentTypeKey);

        var contentTypeService = new Mock<IContentTypeService>();
        contentTypeService.Setup(x => x.Get("productDetails")).Returns(contentType.Object);

        var contentTypeCache = new Mock<IPublishedContentTypeCache>();
        contentTypeCache.Setup(x => x.Get(PublishedItemType.Element, contentTypeKey)).Returns(publishedContentType.Object);

        var singleDropdownEditor = CreateMockDataEditor(Constants.PropertyEditors.Aliases.SingleDropDown);
        var singleMediaEditor = CreateMockDataEditor(Constants.PropertyEditors.Aliases.SingleMediaPicker);
        var singleUrlEditor = CreateMockDataEditor(Constants.PropertyEditors.Aliases.SingleUrlPicker);

        var editors = new PropertyEditorCollection(
            new DataEditorCollection(() => [singleDropdownEditor.editor.Object, singleMediaEditor.editor.Object, singleUrlEditor.editor.Object]));

        var factory = new MerchelloPublishedElementFactory(
            contentTypeCache.Object,
            contentTypeService.Object,
            editors,
            Mock.Of<IVariationContextAccessor>(),
            NullLogger<MerchelloPublishedElementFactory>.Instance);

        var values = new Dictionary<string, object?>
        {
            ["singleDropdown"] = "[\"Large\"]",
            ["singleMedia"] = "[{\"key\":\"11111111-1111-1111-1111-111111111111\"}]",
            ["singleUrl"] = "[{\"name\":\"Docs\",\"url\":\"https://example.com\"}]"
        };

        var element = factory.CreateElement("productDetails", elementKey, values);

        element.ShouldNotBeNull();
        // SingleDropDown already stored as a JSON array string bypasses double FromEditor conversion
        element.GetProperty("singleDropdown")!.GetValue().ShouldBe("[\"Large\"]");
        singleDropdownEditor.valueEditor.Verify(
            v => v.FromEditor(It.IsAny<ContentPropertyData>(), It.IsAny<object?>()),
            Times.Never);

        // SingleMediaPicker & SingleUrlPicker round-trip through FromEditor cleanly
        element.GetProperty("singleMedia")!.GetValue().ShouldBe("normalized:[{\"key\":\"11111111-1111-1111-1111-111111111111\"}]");
        element.GetProperty("singleUrl")!.GetValue().ShouldBe("normalized:[{\"name\":\"Docs\",\"url\":\"https://example.com\"}]");
        singleMediaEditor.valueEditor.Verify(
            v => v.FromEditor(It.IsAny<ContentPropertyData>(), It.IsAny<object?>()),
            Times.Once);
        singleUrlEditor.valueEditor.Verify(
            v => v.FromEditor(It.IsAny<ContentPropertyData>(), It.IsAny<object?>()),
            Times.Once);
    }

    private static Mock<IPublishedPropertyType> CreateEditorPropertyTypeMock(string alias, string editorAlias)
    {
        var mock = CreatePropertyTypeMock(alias, ContentVariation.Nothing);
        mock.SetupGet(x => x.EditorAlias).Returns(editorAlias);
        mock.SetupGet(x => x.DataType).Returns(new PublishedDataType(1, editorAlias, editorAlias, new Lazy<object?>(() => null)));
        return mock;
    }

    private static (Mock<IDataEditor> editor, Mock<IDataValueEditor> valueEditor) CreateMockDataEditor(string alias)
    {
        var valueEditor = new Mock<IDataValueEditor>();
        valueEditor.Setup(v => v.FromEditor(It.IsAny<ContentPropertyData>(), It.IsAny<object?>()))
            .Returns((ContentPropertyData data, object? _) => $"normalized:{data.Value}");

        var editor = new Mock<IDataEditor>();
        editor.SetupGet(e => e.Alias).Returns(alias);
        editor.Setup(e => e.GetValueEditor()).Returns(valueEditor.Object);
        return (editor, valueEditor);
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
