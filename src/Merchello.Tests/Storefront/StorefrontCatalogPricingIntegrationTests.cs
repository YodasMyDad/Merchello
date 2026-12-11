using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Storefront;

[Collection("Integration Tests")]
public class StorefrontCatalogPricingIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public StorefrontCatalogPricingIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CatalogQueries_FallBackCountryToDisplayContext_ApplyTaxUnderDisplayPricesIncTax_AndAvoidMislabelingZeroTax()
    {
        var data = _fixture.CreateDataBuilder();
        var standardVat = data.CreateTaxGroup("UK Standard VAT", 20m);
        var zeroRated = data.CreateTaxGroup("Zero Rated", 0m);
        var apparel = data.CreateProductType("Apparel", "apparel");

        var jacketRoot = data.CreateProductRoot("Taxable Jacket", taxGroup: standardVat, productType: apparel);
        jacketRoot.RootUrl = "taxable-jacket";
        var jacketVariant = data.CreateProduct("Taxable Jacket M", jacketRoot, price: 100m);

        var bookRoot = data.CreateProductRoot("Zero Tax Book", taxGroup: zeroRated, productType: apparel);
        bookRoot.RootUrl = "zero-tax-book";
        data.CreateProduct("Zero Tax Book PB", bookRoot, price: 25m);

        await data.SaveChangesAsync();

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(
                CurrencyCode: "GBP",
                CurrencySymbol: "£",
                DecimalPlaces: 2,
                ExchangeRate: 1m,
                StoreCurrencyCode: "USD",
                DisplayPricesIncTax: true,
                TaxCountryCode: "GB",
                TaxRegionCode: "ENG"));

        var capturedCountries = new List<string?>();
        var priceResolutionMock = new Mock<IPriceResolutionService>();
        priceResolutionMock
            .Setup(p => p.ResolveProductPriceAsync(It.IsAny<PriceResolutionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PriceResolutionRequest, CancellationToken>((req, _) => capturedCountries.Add(req.CountryCode))
            .ReturnsAsync((PriceResolutionRequest req, CancellationToken _) => new ResolvedProductPrice
            {
                UnitPrice = req.ProductId == jacketVariant.Id ? 80m : 20m,
                CurrencyCode = "GBP",
                IsFixedPresentmentOverride = true,
                MarketId = Guid.NewGuid(),
                PriceListId = Guid.NewGuid(),
                PricesIncludeTax = false,
                Source = "MarketPriceList"
            });

        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(t => t.GetApplicableRateAsync(standardVat.Id, "GB", "ENG", It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);
        taxServiceMock
            .Setup(t => t.GetApplicableRateAsync(zeroRated.Id, "GB", "ENG", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0m);

        var service = new StorefrontCatalogService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IProductSearchService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<SlugHelper>(),
            storefrontContextService: storefrontContextMock.Object,
            priceResolutionService: priceResolutionMock.Object,
            taxService: taxServiceMock.Object);

        // 1. GetProductsAsync without explicit countryCode -> inherits GB/ENG, applies 20% VAT to £80 -> £96
        var page = await service.GetProductsAsync(new CatalogQueryParameters { Page = 1, PageSize = 10 });
        capturedCountries.ShouldNotBeEmpty();
        capturedCountries.ShouldAllBe(c => c == "GB");

        var jacketSummary = page.Items.Single(i => i.Id == jacketRoot.Id);
        jacketSummary.MinPrice.ShouldBe(96m);
        jacketSummary.MaxPrice.ShouldBe(96m);
        jacketSummary.PricesIncludeTax.ShouldBeTrue();

        var bookSummary = page.Items.Single(i => i.Id == bookRoot.Id);
        bookSummary.MinPrice.ShouldBe(20m);
        bookSummary.PricesIncludeTax.ShouldBeFalse();

        // 2. GetProductAsync applies tax & accurate PricesIncludeTax on detail + variants
        var jacketDetail = await service.GetProductAsync("taxable-jacket");
        jacketDetail.ShouldNotBeNull();
        jacketDetail.PricesIncludeTax.ShouldBeTrue();
        jacketDetail.Variants.Single().Price.ShouldBe(96m);

        var bookDetail = await service.GetProductAsync("zero-tax-book");
        bookDetail.ShouldNotBeNull();
        bookDetail.PricesIncludeTax.ShouldBeFalse();
        bookDetail.Variants.Single().Price.ShouldBe(20m);

        // 3. SearchAsync also resolves country fallback & tax-inclusive pricing
        var searchResult = await service.SearchAsync(new CatalogQueryParameters { Query = "Taxable", Page = 1, PageSize = 10 });
        var searchJacket = searchResult.Items.Single(i => i.Id == jacketRoot.Id);
        searchJacket.MinPrice.ShouldBe(96m);
        searchJacket.PricesIncludeTax.ShouldBeTrue();
    }
}
