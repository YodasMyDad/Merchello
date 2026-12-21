using System.Text.Json;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.ValueConverters;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Xunit;

namespace Merchello.Tests.Products;

public class DeliveryApiPropertyValueConverterTests
{
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public void ProductPickerValueConverter_DeliveryApiOutput_IsCycleFreeExcludesInternalFieldsAndResolvesImages()
    {
        var rootId = Guid.NewGuid();
        var variant1Id = Guid.NewGuid();
        var variant2Id = Guid.NewGuid();
        var variantMediaKey = Guid.NewGuid();
        var rootMediaKey = Guid.NewGuid();

        var root = new ProductRoot
        {
            Id = rootId,
            RootName = "Trail Runner Shoe",
            RootUrl = "/products/trail-runner",
            IsDigitalProduct = false,
            RootImages = [rootMediaKey.ToString()]
        };

        var variant1 = new Product
        {
            Id = variant1Id,
            ProductRootId = rootId,
            ProductRoot = root,
            Name = "Size 10",
            Sku = "TR-10",
            SupplierSku = "SECRET-SUPPLIER-10",
            CostOfGoods = 18.50m,
            Price = 120m,
            OnSale = true,
            PreviousPrice = 150m,
            AvailableForPurchase = true,
            CanPurchase = true,
            Default = true,
            Url = "/products/trail-runner/size-10",
            Images = [variantMediaKey.ToString()],
            ExcludeRootProductImages = false
        };

        var variant2 = new Product
        {
            Id = variant2Id,
            ProductRootId = rootId,
            ProductRoot = root,
            Name = "Size 11",
            Sku = "TR-11",
            SupplierSku = "SECRET-SUPPLIER-11",
            CostOfGoods = 19.00m,
            Price = 120m,
            AvailableForPurchase = true,
            CanPurchase = true,
            ExcludeRootProductImages = true,
            Images = ["/media/already-resolved.jpg"]
        };

        // Introduce circular navigation reference just like EF Core produces
        root.Products = [variant1, variant2];

        var productServiceMock = new Mock<IProductService>();
        productServiceMock
            .Setup(x => x.GetVariantsByIds(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([variant1, variant2]);

        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(variantMediaKey.ToString())).Returns("/media/v10.jpg");
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(rootMediaKey.ToString())).Returns("/media/root.jpg");
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl("/media/already-resolved.jpg")).Returns((string?)null);

        var scopeFactory = CreateScopeFactory(services =>
        {
            services.AddSingleton(productServiceMock.Object);
            services.AddSingleton(mediaUrlResolverMock.Object);
        });

        var converter = new ProductPickerValueConverter(scopeFactory);
        var owner = new Mock<IPublishedElement>().Object;
        var propType = new Mock<IPublishedPropertyType>().Object;

        converter.GetDeliveryApiPropertyValueType(propType).ShouldBe(typeof(IEnumerable<DeliveryApiProductDto>));
        converter.GetDeliveryApiPropertyCacheLevel(propType).ShouldBe(PropertyCacheLevel.None);
        converter.GetDeliveryApiPropertyCacheLevelForExpansion(propType).ShouldBe(PropertyCacheLevel.None);

        // Request in reverse order (variant2, variant1) to verify order preservation
        var output = converter.ConvertIntermediateToDeliveryApiObject(
            owner,
            propType,
            PropertyCacheLevel.None,
            $"{variant2Id},{variant1Id}",
            preview: false,
            expanding: false);

        var dtos = output.ShouldBeAssignableTo<IEnumerable<DeliveryApiProductDto>>()!.ToList();
        dtos.Count.ShouldBe(2);
        dtos[0].Id.ShouldBe(variant2Id);
        dtos[0].Images.ShouldBe(["/media/already-resolved.jpg"]); // ExcludeRootProductImages = true

        dtos[1].Id.ShouldBe(variant1Id);
        dtos[1].RootName.ShouldBe("Trail Runner Shoe");
        dtos[1].RootUrl.ShouldBe("/products/trail-runner");
        dtos[1].Price.ShouldBe(120m);
        dtos[1].OnSale.ShouldBeTrue();
        dtos[1].PreviousPrice.ShouldBe(150m);
        dtos[1].Images.ShouldBe(["/media/v10.jpg", "/media/root.jpg"]);

        // Serializes without circular reference exception and leaks NO internal fields
        var json = JsonSerializer.Serialize(dtos, CamelCaseJson);
        json.ShouldNotContain("costOfGoods", Case.Insensitive);
        json.ShouldNotContain("supplierSku", Case.Insensitive);
        json.ShouldNotContain("SECRET-SUPPLIER");
    }

    [Fact]
    public void CollectionPickerValueConverter_DeliveryApiOutput_IsCycleFreeAndPreservesOrder()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var imageKey = Guid.NewGuid();
        var col1 = new ProductCollection { Id = id1, Name = "Featured", Slug = "featured" };
        var col2 = new ProductCollection
        {
            Id = id2,
            Name = "Summer Sale",
            Slug = "summer-sale",
            Description = "Warm weather picks",
            ImageMediaKey = imageKey,
            PageTitle = "Summer Sale SEO",
            MetaDescription = "Save up to 40%",
            NoIndex = true,
            DefaultSortOrder = CollectionSortOrder.PriceAsc,
            CollectionType = CollectionType.Automated
        };
        var root = new ProductRoot { Id = Guid.NewGuid(), RootName = "Hat", Collections = [col1] };
        col1.Products = [root];

        var serviceMock = new Mock<IProductCollectionService>();
        serviceMock
            .Setup(x => x.GetCollectionsByIds(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([col1, col2]);

        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(imageKey)).Returns("/media/summer-sale.jpg");

        var converter = new CollectionPickerValueConverter(CreateScopeFactory(s =>
        {
            s.AddSingleton(serviceMock.Object);
            s.AddSingleton(mediaUrlResolverMock.Object);
        }));
        var owner = new Mock<IPublishedElement>().Object;
        var propType = new Mock<IPublishedPropertyType>().Object;

        converter.GetDeliveryApiPropertyValueType(propType).ShouldBe(typeof(IEnumerable<DeliveryApiCollectionDto>));
        converter.GetDeliveryApiPropertyCacheLevel(propType).ShouldBe(PropertyCacheLevel.None);

        var output = converter.ConvertIntermediateToDeliveryApiObject(
            owner, propType, PropertyCacheLevel.None, $"{id2},{id1}", false, false);

        var dtos = output.ShouldBeAssignableTo<IEnumerable<DeliveryApiCollectionDto>>()!.ToList();
        dtos.Select(c => c.Id).ShouldBe([id2, id1]);
        dtos[0].Name.ShouldBe("Summer Sale");
        dtos[0].Slug.ShouldBe("summer-sale");
        dtos[0].Description.ShouldBe("Warm weather picks");
        dtos[0].ImageMediaKey.ShouldBe(imageKey);
        dtos[0].ImageUrl.ShouldBe("/media/summer-sale.jpg");
        dtos[0].PageTitle.ShouldBe("Summer Sale SEO");
        dtos[0].MetaDescription.ShouldBe("Save up to 40%");
        dtos[0].NoIndex.ShouldBeTrue();
        dtos[0].DefaultSortOrder.ShouldBe(CollectionSortOrder.PriceAsc);
        dtos[0].CollectionType.ShouldBe(CollectionType.Automated);

        var json = JsonSerializer.Serialize(dtos, CamelCaseJson);
        json.ShouldContain("Summer Sale");
        json.ShouldContain("/media/summer-sale.jpg");
    }

    [Fact]
    public void ProductTypePickerValueConverter_DeliveryApiOutput_IsCycleFreeAndPreservesOrder()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var t1 = new ProductType { Id = id1, Name = "Apparel", Alias = "apparel" };
        var t2 = new ProductType { Id = id2, Name = "Footwear", Alias = "footwear" };
        t1.Products = [new ProductRoot { Id = Guid.NewGuid(), ProductType = t1, ProductTypeId = id1 }];

        var serviceMock = new Mock<IProductTypeService>();
        serviceMock
            .Setup(x => x.GetProductTypesByIds(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([t1, t2]);

        var converter = new ProductTypePickerValueConverter(CreateScopeFactory(s => s.AddSingleton(serviceMock.Object)));
        var owner = new Mock<IPublishedElement>().Object;
        var propType = new Mock<IPublishedPropertyType>().Object;

        converter.GetDeliveryApiPropertyValueType(propType).ShouldBe(typeof(IEnumerable<DeliveryApiProductTypeDto>));

        var output = converter.ConvertIntermediateToDeliveryApiObject(
            owner, propType, PropertyCacheLevel.None, $"{id2},{id1}", false, false);

        var dtos = output.ShouldBeAssignableTo<IEnumerable<DeliveryApiProductTypeDto>>()!.ToList();
        dtos.Select(t => t.Alias).ShouldBe(["footwear", "apparel"]);

        var json = JsonSerializer.Serialize(dtos, CamelCaseJson);
        json.ShouldContain("footwear");
    }

    [Fact]
    public void FilterGroupAndFilterValueConverters_DeliveryApiOutput_AreCycleFreeAndResolveImageUrls()
    {
        var groupId = Guid.NewGuid();
        var f1Id = Guid.NewGuid();
        var f2Id = Guid.NewGuid();
        var swatchMediaId = Guid.NewGuid();

        var group = new ProductFilterGroup
        {
            Id = groupId,
            Name = "Color",
            SortOrder = 1
        };

        var filter1 = new ProductFilter
        {
            Id = f1Id,
            Name = "Blue",
            SortOrder = 2,
            HexColour = "#0000FF",
            Image = swatchMediaId,
            ProductFilterGroupId = groupId,
            ParentGroup = group // Circular reference!
        };

        var filter2 = new ProductFilter
        {
            Id = f2Id,
            Name = "Red",
            SortOrder = 1,
            HexColour = "#FF0000",
            ProductFilterGroupId = groupId,
            ParentGroup = group // Circular reference!
        };

        group.Filters = [filter1, filter2];

        var filterServiceMock = new Mock<IProductFilterService>();
        filterServiceMock
            .Setup(x => x.GetFilterGroupsByIds(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([group]);
        filterServiceMock
            .Setup(x => x.GetFiltersByIds(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([filter1, filter2]);

        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(swatchMediaId)).Returns("/media/blue-swatch.png");

        var scopeFactory = CreateScopeFactory(s =>
        {
            s.AddSingleton(filterServiceMock.Object);
            s.AddSingleton(mediaUrlResolverMock.Object);
        });

        var owner = new Mock<IPublishedElement>().Object;
        var propType = new Mock<IPublishedPropertyType>().Object;

        var groupConverter = new FilterGroupPickerValueConverter(scopeFactory);
        groupConverter.GetDeliveryApiPropertyValueType(propType).ShouldBe(typeof(IEnumerable<DeliveryApiFilterGroupDto>));
        var groupOutput = groupConverter.ConvertIntermediateToDeliveryApiObject(
            owner, propType, PropertyCacheLevel.None, groupId.ToString(), false, false);
        var groupDtos = groupOutput.ShouldBeAssignableTo<IEnumerable<DeliveryApiFilterGroupDto>>()!.ToList();
        groupDtos.Count.ShouldBe(1);
        groupDtos[0].Filters.Select(f => f.Name).ShouldBe(["Red", "Blue"]); // Sorted by SortOrder
        groupDtos[0].Filters[1].ImageUrl.ShouldBe("/media/blue-swatch.png");
        JsonSerializer.Serialize(groupDtos, CamelCaseJson).ShouldContain("blue-swatch.png");

        var valueConverter = new FilterValuePickerValueConverter(scopeFactory);
        valueConverter.GetDeliveryApiPropertyValueType(propType).ShouldBe(typeof(IEnumerable<DeliveryApiFilterDto>));
        var valueOutput = valueConverter.ConvertIntermediateToDeliveryApiObject(
            owner, propType, PropertyCacheLevel.None, $"{f1Id},{f2Id}", false, false);
        var valueDtos = valueOutput.ShouldBeAssignableTo<IEnumerable<DeliveryApiFilterDto>>()!.ToList();
        valueDtos.Select(f => f.Id).ShouldBe([f1Id, f2Id]);
        valueDtos[0].ImageUrl.ShouldBe("/media/blue-swatch.png");
        JsonSerializer.Serialize(valueDtos, CamelCaseJson).ShouldContain("#0000FF");
    }

    [Fact]
    public void AllPickerConverters_ReturnEmptyEnumerable_WhenIntermediateIsNullOrInvalid()
    {
        var scopeFactory = CreateScopeFactory(_ => { });
        var owner = new Mock<IPublishedElement>().Object;
        var propType = new Mock<IPublishedPropertyType>().Object;

        new ProductPickerValueConverter(scopeFactory)
            .ConvertIntermediateToDeliveryApiObject(owner, propType, PropertyCacheLevel.None, null, false, false)
            .ShouldBeAssignableTo<IEnumerable<DeliveryApiProductDto>>()!.ShouldBeEmpty();

        new CollectionPickerValueConverter(scopeFactory)
            .ConvertIntermediateToDeliveryApiObject(owner, propType, PropertyCacheLevel.None, "not-a-guid", false, false)
            .ShouldBeAssignableTo<IEnumerable<DeliveryApiCollectionDto>>()!.ShouldBeEmpty();

        new ProductTypePickerValueConverter(scopeFactory)
            .ConvertIntermediateToDeliveryApiObject(owner, propType, PropertyCacheLevel.None, "", false, false)
            .ShouldBeAssignableTo<IEnumerable<DeliveryApiProductTypeDto>>()!.ShouldBeEmpty();

        new FilterGroupPickerValueConverter(scopeFactory)
            .ConvertIntermediateToDeliveryApiObject(owner, propType, PropertyCacheLevel.None, "   ", false, false)
            .ShouldBeAssignableTo<IEnumerable<DeliveryApiFilterGroupDto>>()!.ShouldBeEmpty();

        new FilterValuePickerValueConverter(scopeFactory)
            .ConvertIntermediateToDeliveryApiObject(owner, propType, PropertyCacheLevel.None, null, false, false)
            .ShouldBeAssignableTo<IEnumerable<DeliveryApiFilterDto>>()!.ShouldBeEmpty();
    }

    private static IServiceScopeFactory CreateScopeFactory(Action<ServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }
}
