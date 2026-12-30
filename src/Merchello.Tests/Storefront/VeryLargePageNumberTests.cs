using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Search;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Search.Core.Services;
using Xunit;
using UmbracoSearchResult = Umbraco.Cms.Search.Core.Models.Searching.SearchResult;

namespace Merchello.Tests.Storefront;

/// <summary>
/// Page numbers come from the address, so anyone can ask for page 2147483647. Every public list answers with an empty page.
/// </summary>
[Collection("Integration Tests")]
public class VeryLargePageNumberTests : IClassFixture<ServiceTestFixture>
{
    private const int LastPossiblePage = int.MaxValue;
    private const int PageSize = 24;

    private readonly ServiceTestFixture _fixture;

    public VeryLargePageNumberTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IEFCoreScopeProvider<MerchelloDbContext> ScopeProvider => _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

    [Theory]
    [InlineData(SearchSortOptions.NameAsc)] // Pages in the database
    [InlineData(SearchSortOptions.PriceAsc)] // Pages in memory
    public async Task Catalogue(string sortBy)
    {
        await SeedAsync();

        var result = await _fixture.GetService<IStorefrontCatalogService>().GetProductsAsync(
            new CatalogQueryParameters { Page = LastPossiblePage, PageSize = PageSize, SortBy = sortBy });

        result.Items.ShouldBeEmpty();
        result.TotalItems.ShouldBe(3);
    }

    [Theory]
    [InlineData(false, SearchSortOptions.NameAsc)]
    [InlineData(false, SearchSortOptions.PriceAsc)]
    [InlineData(true, SearchSortOptions.NameAsc)]
    public async Task Search(bool useLucene, string sortBy)
    {
        await SeedAsync();
        using var lucene = new LuceneSearchProvider(ScopeProvider);
        ISearchProvider provider = useLucene ? lucene : new DatabaseSearchProvider(ScopeProvider);

        var result = await provider.SearchAsync(new SearchQuery { Page = LastPossiblePage, PageSize = PageSize, SortBy = sortBy });

        result.Hits.ShouldBeEmpty();
        result.TotalCount.ShouldBe(3);
    }

    [Fact]
    public async Task UmbracoSearch()
    {
        var searcher = new Mock<ISearcher>();
        searcher.SetReturnsDefault(Task.FromResult(new UmbracoSearchResult(3, [], [])));
        var resolver = new Mock<ISearcherResolver>();
        resolver.Setup(r => r.GetSearcher(MerchelloSearchConstants.DefaultIndexAlias)).Returns(searcher.Object);
        var provider = new UmbracoSearchProvider(ScopeProvider, NullLogger<UmbracoSearchProvider>.Instance, searcherResolver: resolver.Object);

        var result = await provider.SearchAsync(new SearchQuery { Page = LastPossiblePage, PageSize = PageSize });

        result.Hits.ShouldBeEmpty();
        // Searchers work with (skip + 1) * take, which has to stay a valid number as well
        var numbers = searcher.Invocations.ShouldHaveSingleItem().Arguments.OfType<int>().ToList();
        numbers.ShouldContain(PageSize);
        numbers.ShouldAllBe(n => n >= 0 && (n + 1L) * PageSize <= int.MaxValue);
    }

    [Fact]
    public async Task ProductsOfACollection()
    {
        var (collection, _) = await SeedAsync();

        var result = await _fixture.GetService<IProductCollectionService>().GetCollectionProductsAsync(
            new CollectionProductsQueryParameters { CollectionId = collection.Id, Page = LastPossiblePage, PageSize = PageSize });

        result.ShouldNotBeNull().Items.ShouldBeEmpty();
        result.TotalItems.ShouldBe(3);
    }

    [Fact]
    public async Task Reviews()
    {
        var (_, product) = await SeedAsync();

        var result = await _fixture.GetService<IReviewService>().GetProductReviewsAsync(
            new StorefrontReviewQueryParameters { ProductRootId = product.Id, Page = LastPossiblePage, PageSize = PageSize });

        result.Items.ShouldBeEmpty();
        result.TotalItems.ShouldBe(1);
    }

    [Theory]
    [InlineData(ProductOrderBy.DateCreated, LastPossiblePage, PageSize)]
    [InlineData(ProductOrderBy.PriceAsc, LastPossiblePage, PageSize)]
    [InlineData(ProductOrderBy.Popularity, LastPossiblePage, PageSize)]
    [InlineData(ProductOrderBy.DateCreated, 2, int.MaxValue)] // How some sites ask for all products at once
    public async Task ProductsForASiteBuilder(ProductOrderBy orderBy, int page, int pageSize)
    {
        await SeedAsync();
        var products = _fixture.GetService<IProductService>();
        var parameters = new ProductQueryParameters { CurrentPage = page, AmountPerPage = pageSize, OrderBy = orderBy };

        var result = await products.QueryProducts(parameters);
        var summary = await products.QueryProductsSummary(parameters);

        result.Items.ShouldBeEmpty();
        result.TotalItems.ShouldBe(3);
        summary.Items.ShouldBeEmpty();
        summary.TotalItems.ShouldBe(3);
    }

    [Fact]
    public async Task ReturnsOfACustomer()
    {
        var data = _fixture.CreateDataBuilder();
        Customer customer = data.CreateCustomer("ada@example.com");
        Invoice invoice = data.CreateInvoice("ada@example.com", 10m, customer);
        _fixture.DbContext.Returns.Add(new Return { RmaNumber = "RMA-1", InvoiceId = invoice.Id, CustomerId = customer.Id });
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await _fixture.GetService<IReturnService>().QueryReturnsAsync(
            new ReturnQueryParameters { CustomerId = customer.Id, Page = LastPossiblePage, PageSize = PageSize });

        result.Items.ShouldBeEmpty();
        result.TotalItems.ShouldBe(1);
    }

    [Fact]
    public async Task OrdersOfACustomer()
    {
        var data = _fixture.CreateDataBuilder();
        Customer customer = data.CreateCustomer("ada@example.com");
        Invoice invoice = data.CreateInvoice("ada@example.com", 10m, customer);
        data.CreateOrder(invoice, data.CreateWarehouse());
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await _fixture.GetService<ICustomerAccountService>().GetOrderHistoryAsync(customer.Id, LastPossiblePage, PageSize);

        result.Orders.ShouldBeEmpty();
        result.TotalOrders.ShouldBe(1);
    }

    private async Task<(ProductCollection Collection, ProductRoot Product)> SeedAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "US");
        var collection = data.CreateProductCollection("Winter");
        var roots = new List<ProductRoot>();
        foreach (var name in new[] { "Hat", "Scarf", "Gloves" })
        {
            var root = data.CreateProductRoot(name);
            root.Collections.Add(collection);
            data.AddWarehouseToProductRoot(root, warehouse);
            data.CreateProductWarehouse(data.CreateProduct(name, root, price: 10m), warehouse, stock: 5, trackStock: true);
            roots.Add(root);
        }

        _fixture.DbContext.ProductReviews.Add(new ProductReview
        {
            Id = Guid.NewGuid(),
            ProductRootId = roots[0].Id,
            Rating = 5,
            AuthorName = "Ada",
            AuthorEmail = "ada@example.com",
            Title = "Warm",
            Body = "Keeps the wind out",
            Status = ReviewStatus.Approved
        });
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (collection, roots[0]);
    }
}
