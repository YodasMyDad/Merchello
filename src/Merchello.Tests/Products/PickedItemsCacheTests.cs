using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Products.ValueConverters;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Umbraco converts the value of a picker at every read. That must not ask the database each time, and a change in the
/// Backoffice must still show at once.
/// </summary>
[Collection("Integration Tests")]
public class PickedItemsCacheTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ProductCollectionService _collections;
    private readonly ProductFilterService _filters;
    private readonly ProductTypeService _types;
    private readonly IServiceScopeFactory _scopes;

    public PickedItemsCacheTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        var cache = new CacheService(
            new AppCaches(new ObjectCacheAppCache(), NoAppCache.Instance, new IsolatedCaches(_ => new ObjectCacheAppCache())),
            Options.Create(new CacheOptions { DefaultTtlSeconds = 300 }));
        var database = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        _collections = new ProductCollectionService(
            database, _fixture.GetService<ProductCollectionFactory>(), NullLogger<ProductCollectionService>.Instance, cacheService: cache);
        _filters = new ProductFilterService(
            database, new ProductFilterGroupFactory(), new ProductFilterFactory(), NullLogger<ProductFilterService>.Instance, cacheService: cache);
        _types = new ProductTypeService(
            database, _fixture.GetService<ProductTypeFactory>(), new SlugHelper(), NullLogger<ProductTypeService>.Instance, cacheService: cache);
        _scopes = new ServiceCollection()
            .AddSingleton<ICacheService>(cache)
            .AddSingleton<IProductCollectionService>(_collections)
            .AddSingleton<IProductFilterService>(_filters)
            .AddSingleton<IProductTypeService>(_types)
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    public async Task ACollection_IsReadOnce_AndChangesAtOnce()
    {
        var id = (await _collections.CreateProductCollection("Old")).ResultObject!.Id;
        string Read() => string.Join(',', Convert<ProductCollection>(new CollectionPickerValueConverter(_scopes), id).Select(c => c.Name));

        await ShouldBeCachedAsync(Read, "UPDATE merchelloProductCollections SET Name = 'Unseen'");
        (await _collections.UpdateProductCollection(id, "New")).Success.ShouldBeTrue();
        Read().ShouldBe("New");
        (await _collections.DeleteProductCollection(id)).Success.ShouldBeTrue();
        Read().ShouldBe("");
    }

    [Fact]
    public async Task AProductType_IsReadOnce_AndChangesAtOnce()
    {
        var id = (await _types.CreateProductType("Old")).ResultObject!.Id;
        string Read() => string.Join(',', Convert<ProductType>(new ProductTypePickerValueConverter(_scopes), id).Select(t => t.Name));

        await ShouldBeCachedAsync(Read, "UPDATE merchelloProductTypes SET Name = 'Unseen'");
        (await _types.UpdateProductType(id, "New")).Success.ShouldBeTrue();
        Read().ShouldBe("New");
        (await _types.DeleteProductType(id)).Success.ShouldBeTrue();
        Read().ShouldBe("");
    }

    [Fact]
    public async Task AFilterGroup_IsReadOnce_AndChangesAtOnce()
    {
        var id = (await _filters.CreateFilterGroup("Old")).ResultObject!.Id;
        string Read() => string.Join(',', Convert<ProductFilterGroup>(new FilterGroupPickerValueConverter(_scopes), id)
            .Select(g => string.Join(' ', [g.Name, .. g.Filters.OrderBy(f => f.SortOrder).Select(f => f.Name)])));

        await ShouldBeCachedAsync(Read, "UPDATE merchelloProductFilterGroups SET Name = 'Unseen'");
        (await _filters.UpdateFilterGroup(id, "New", sortOrder: null)).Success.ShouldBeTrue();
        Read().ShouldBe("New");
        var red = await AddAsync("Red");
        Read().ShouldBe("New Red");
        var blue = await AddAsync("Blue");
        Read().ShouldBe("New Red Blue");
        (await _filters.ReorderFilters(id, [blue, red])).Success.ShouldBeTrue();
        Read().ShouldBe("New Blue Red");
        (await _filters.DeleteFilterGroup(id)).Success.ShouldBeTrue();
        Read().ShouldBe("");

        async Task<Guid> AddAsync(string name) =>
            (await _filters.CreateFilter(new CreateFilterParameters { Name = name, FilterGroupId = id })).ResultObject!.Id;
    }

    [Fact]
    public async Task AFilter_IsReadOnce_AndChangesAtOnce()
    {
        var group = (await _filters.CreateFilterGroup("Colour")).ResultObject!.Id;
        var id = (await _filters.CreateFilter(new CreateFilterParameters { Name = "Old", FilterGroupId = group })).ResultObject!.Id;
        string Read() => string.Join(',', Convert<ProductFilter>(new FilterValuePickerValueConverter(_scopes), id).Select(f => f.Name));

        await ShouldBeCachedAsync(Read, "UPDATE merchelloProductFilters SET Name = 'Unseen'");
        (await _filters.UpdateFilter(new UpdateFilterParameters { FilterId = id, Name = "New" })).Success.ShouldBeTrue();
        Read().ShouldBe("New");
        (await _filters.DeleteFilter(id)).Success.ShouldBeTrue();
        Read().ShouldBe("");
    }

    /// <summary>Changes the row behind the back of the shop, so a read that asks the database again shows it.</summary>
    private async Task ShouldBeCachedAsync(Func<string> read, string sql)
    {
        read().ShouldBe("Old");
        await using var db = _fixture.CreateDbContext();
        (await db.Database.ExecuteSqlRawAsync(sql)).ShouldBe(1);
        read().ShouldBe("Old");
    }

    private static IEnumerable<T> Convert<T>(PropertyValueConverterBase converter, Guid id) =>
        converter.ConvertIntermediateToObject(
            Mock.Of<IPublishedElement>(), Mock.Of<IPublishedPropertyType>(), PropertyCacheLevel.None, id.ToString(), preview: false)
            .ShouldBeAssignableTo<IEnumerable<T>>()!;
}
