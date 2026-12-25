using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// A list sorted by price follows the prices on the page, which include the tax of each product.
/// </summary>
[Collection("Integration Tests")]
public class ShownPriceSortTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(ProductOrderBy.PriceAsc)]
    [InlineData(ProductOrderBy.PriceDesc)]
    public async Task PriceSort_WithMixedTaxRates_FollowsThePricesOnThePage(ProductOrderBy orderBy)
    {
        await CreateProductsAsync();
        var context = new StorefrontDisplayContext("GBP", "£", 2, 1m, "GBP", true, "GB", null);
        var getShownPrices = StorefrontWidgetPriceResolver.CreateShownPriceLookup(
            context, fixture.GetService<ITaxService>(), fixture.GetService<ICurrencyService>());

        List<string> names = [];
        for (var page = 1; page <= 3; page++)
        {
            var result = await fixture.GetService<IProductService>().QueryProducts(new ProductQueryParameters
            {
                OrderBy = orderBy, GetShownPricesAsync = getShownPrices, CurrentPage = page, AmountPerPage = 2
            });
            result.TotalItems.ShouldBe(5);
            names.AddRange(result.Items.Select(p => p.ProductRoot.RootName!));
        }

        // Shown: book 10.00 (0%), lamp 10.80 (9 + 20%), pen 11.00 (0%), sale 11.40 (9.50 + 20%), mug 12.00 (10 + 20%)
        string[] expected = ["book", "lamp", "pen", "sale", "mug"];
        names.ShouldBe(orderBy == ProductOrderBy.PriceAsc ? expected : expected.Reverse());
    }

    [Fact]
    public async Task PriceSort_WithoutShownPrices_StillFollowsTheStorePrice()
    {
        await CreateProductsAsync();

        var result = await fixture.GetService<IProductService>().QueryProducts(new ProductQueryParameters { OrderBy = ProductOrderBy.PriceAsc });

        result.Items.Select(p => p.Price).ShouldBeInOrder();
        result.TotalItems.ShouldBe(5);
    }

    private async Task CreateProductsAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        var standard = builder.CreateTaxGroup("Standard", 20m);
        var zero = builder.CreateTaxGroup("Zero", 0m);
        foreach (var (name, price, tax) in new[] { ("mug", 10m, standard), ("book", 10m, zero), ("pen", 11m, zero), ("lamp", 9m, standard), ("sale", 9.5m, standard) })
        {
            var product = builder.CreateProduct(name, builder.CreateProductRoot(name, tax), price);
            if (name == "sale")
            {
                product.OnSale = true;
                product.PreviousPrice = 50m;
            }
        }

        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }
}
