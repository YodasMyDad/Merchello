using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ProductFeeds;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Middleware;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ProductFeeds;

/// <summary>
/// Google sends back the item ID of the feed in the automated discount link. A feed can use the variant ID or the SKU as
/// item ID, so the discount must find the variant for both. The shop compares the offer with the variant ID.
/// </summary>
[Collection("Integration Tests")]
public class GoogleAutoDiscountOfferIdTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string MerchantId = "merchant-1";

    private readonly ServiceTestFixture _fixture;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public GoogleAutoDiscountOfferIdTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        GoogleAutoDiscountService.ResetRefreshCooldownForTesting();
    }

    public void Dispose() => _key.Dispose();

    [Theory]
    [InlineData("sku", "KETTLE-RED")]
    [InlineData("sku", " KETTLE  RED ")]
    [InlineData("sku", null)]
    [InlineData("productId", "KETTLE-RED")]
    public async Task ItemIdOfTheFeed_ReachesTheShopAsTheVariantId(string productIdSource, string? sku)
    {
        var product = await AddProductAsync(sku);
        var itemId = await GetFeedItemIdAsync(productIdSource);
        // Google removes spaces at the ends and keeps one of several spaces in a row.
        var offerId = string.Join(' ', itemId.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        var discount = await OpenLinkAsync(offerId);

        discount.OfferId.ShouldBe(product.Id.ToString());
    }

    [Theory]
    [InlineData("kettle-red")]
    [InlineData("KETTLE")]
    [InlineData("KETTLE-RED-XL")]
    [InlineData("%")]
    public async Task AnotherSku_DoesNotMatch(string offerId)
    {
        await AddProductAsync("KETTLE-RED");

        (await OpenLinkAsync(offerId)).OfferId.ShouldBe(offerId);
    }

    [Fact]
    public async Task ASkuOfTwoVariants_DoesNotMatch_BecauseThePriceCouldBeOfTheOther()
    {
        await AddProductAsync("KETTLE-RED");
        await AddProductAsync("KETTLE-RED");

        (await OpenLinkAsync("KETTLE-RED")).OfferId.ShouldBe("KETTLE-RED");
    }

    [Fact]
    public async Task ASkuOfAVariantThatIsNotInTheFeed_DoesNotCountAsASecondMatch()
    {
        var product = await AddProductAsync("KETTLE-RED");
        await AddProductAsync("KETTLE-RED", p => p.RemoveFromFeed = true);
        await AddProductAsync("KETTLE-RED", p => p.ProductRoot.Status = ProductStatus.Archived);

        (await OpenLinkAsync("KETTLE-RED")).OfferId.ShouldBe(product.Id.ToString());
    }

    [Fact]
    public async Task EqualSkuInAnotherStore_MatchesTheProductOfTheActiveStore()
    {
        var first = await AddProductAsync("KETTLE-RED");
        var second = await AddProductAsync("KETTLE-RED");
        var other = await AddProductAsync("ONLY-IN-FIRST");
        var stores = new MerchelloStoreFactory();
        var firstStore = await AddStoreAsync(stores.CreateStore("first", "First", "USD", "US", isDefault: true), first, other);
        var secondStore = await AddStoreAsync(stores.CreateStore("second", "Second", "USD", "US"), second);
        var context = _fixture.GetService<IStoreContext>();

        using (context.BeginScope(firstStore.Id, "first", isDefaultStore: true, isMultiStoreActive: true))
        {
            (await OpenLinkAsync("KETTLE-RED")).OfferId.ShouldBe(first.Id.ToString());
        }

        using (context.BeginScope(secondStore.Id, "second", isDefaultStore: false, isMultiStoreActive: true))
        {
            (await OpenLinkAsync("KETTLE-RED")).OfferId.ShouldBe(second.Id.ToString());
            (await OpenLinkAsync("ONLY-IN-FIRST")).OfferId.ShouldBe("ONLY-IN-FIRST");
        }
    }

    [Fact]
    public async Task ASkuThatLooksLikeAnId_StillFindsItsVariant()
    {
        var sku = Guid.NewGuid().ToString().ToUpperInvariant();
        var product = await AddProductAsync(sku);

        (await OpenLinkAsync(sku)).OfferId.ShouldBe(product.Id.ToString());
    }

    private async Task<Product> AddProductAsync(string? sku, Action<Product>? configure = null)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var builder = _fixture.CreateDataBuilder();
        var type = builder.CreateProductType($"Type {Guid.NewGuid():N}", Guid.NewGuid().ToString("N"));
        var warehouse = builder.CreateWarehouse("Main", "US");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US" }]);
        var root = builder.CreateProductRoot("Kettle", builder.CreateTaxGroup("None", 0m), type);
        builder.AddWarehouseToProductRoot(root, warehouse);
        var product = builder.CreateProduct("Kettle", root, 100m);
        product.Sku = sku;
        builder.CreateProductWarehouse(product, warehouse, stock: 5);
        configure?.Invoke(product);
        await builder.SaveChangesAsync();
        return product;
    }

    private async Task<MerchelloStore> AddStoreAsync(MerchelloStore store, params Product[] products)
    {
        store.RestrictCatalogToAssignedProducts = true;
        var db = _fixture.DbContext;
        db.MerchelloStores.Add(store);
        db.MerchelloStoreProducts.AddRange(products.Select(p => new MerchelloStoreProduct { StoreId = store.Id, ProductRootId = p.ProductRootId }));
        await db.SaveChangesAsync();
        return store;
    }

    private async Task<string> GetFeedItemIdAsync(string productIdSource)
    {
        var registry = new Mock<IProductFeedResolverRegistry>();
        registry.Setup(x => x.GetResolvers()).Returns([]);
        var shippingProviders = new Mock<IShippingProviderManager>();
        shippingProviders.Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var generator = ActivatorUtilities.CreateInstance<GoogleProductFeedGenerator>(
            _fixture.ServiceProvider, registry.Object, Mock.Of<IProductFeedMediaUrlResolver>(), shippingProviders.Object);
        var feed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "Feed",
            Slug = "feed",
            CountryCode = "US",
            CurrencyCode = "USD",
            LanguageCode = "en",
            OptionsJson = JsonSerializer.Serialize(new { productIdSource })
        };
        XNamespace g = "http://base.google.com/ns/1.0";
        return XDocument.Parse((await generator.GenerateAsync(feed)).Xml).Descendants(g + "id").First().Value;
    }

    /// <summary>Opens a product page with a signed Google link, and returns the discount that the shop then sees.</summary>
    private async Task<GoogleAutoDiscountActiveDto> OpenLinkAsync(string offerId)
    {
        var point = _key.ExportParameters(includePrivateParameters: false).Q;
        var keys = JsonSerializer.Serialize(new { keys = new[] { new { kty = "EC", crv = "P-256", kid = "k", x = Encode(point.X!), y = Encode(point.Y!) } } });
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient("GoogleAutoDiscount")).Returns(() => new HttpClient(new KeyHandler(keys)));
        var service = ActivatorUtilities.CreateInstance<GoogleAutoDiscountService>(
            _fixture.ServiceProvider,
            http.Object,
            new UncachedService(),
            Options.Create(new ProductFeedSettings { GoogleAutoDiscountPublicKeyUrl = "https://keys.test/keys.json" }));
        var feeds = new Mock<IProductFeedService>();
        feeds.Setup(x => x.GetAutoDiscountMerchantIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([MerchantId]);
        var middleware = new GoogleAutoDiscountMiddleware(
            _ => Task.CompletedTask, new EphemeralDataProtectionProvider(), NullLogger<GoogleAutoDiscountMiddleware>.Instance);
        var context = new DefaultHttpContext { RequestServices = _fixture.ServiceProvider };
        context.Request.Method = HttpMethods.Get;
        context.Request.QueryString = QueryString.Create("pv2", CreateToken(offerId));

        await middleware.InvokeAsync(context, feeds.Object, service);

        return context.Items["MerchelloGoogleAutoDiscount"].ShouldBeOfType<GoogleAutoDiscountActiveDto>();
    }

    private string CreateToken(string offerId)
    {
        var header = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", typ = "JWT", kid = "k" }));
        var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(
            new { m = MerchantId, exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), p = 90m, c = "USD", o = offerId }));
        var signature = _key.SignData(Encoding.UTF8.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{header}.{payload}.{Encode(signature)}";
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class KeyHandler(string keys) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(keys, Encoding.UTF8, "application/json") });
    }

    private sealed class UncachedService : ICacheService
    {
        public Task<T> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, TimeSpan? ttl = null, IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) =>
            factory(cancellationToken);

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
