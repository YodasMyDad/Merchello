using System.Xml.Linq;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Storefront;

/// <summary>
/// Hundreds of random stock situations: product page, category pages, search and feed say the same as
/// WarehouseService.SelectWarehouseForProduct, which is what checkout asks.
/// </summary>
[Collection("Integration Tests")]
public class RandomStockAgreementTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public async Task EverySurface_AgreesWithCheckout(int seed, bool restricted)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var r = new Random(seed);
        var b = fixture.CreateDataBuilder();
        var tax = b.CreateTaxGroup("VAT", 20m);
        var type = b.CreateProductType("T", "t");
        Warehouse Wh(string n, string c)
        {
            var w = b.CreateWarehouse(n, c);
            w.SetServiceRegions([new WarehouseServiceRegion { CountryCode = c }]);
            return w;
        }

        Warehouse[] whs = [Wh("A", "US"), Wh("B", "US"), Wh("C", "DE")];
        var shapes = new Dictionary<Guid, string>();
        var onlyDigital = new HashSet<Guid>();
        var all = new List<Product>();
        // A product with reserved stock cannot become a bundle, but earlier versions left bundles with some
        var reservedOfBundles = new List<(ProductWarehouse Row, int Reserved)>();
        for (var i = 0; i < 240; i++)
        {
            var root = b.CreateProductRoot($"P{i:000}", tax, type);
            root.RootUrl = $"p{i}";
            var linked = whs.Where(_ => r.Next(2) == 0).ToList();
            foreach (var w in linked) b.AddWarehouseToProductRoot(root, w, r.Next(5));
            if (r.Next(12) == 0) root.IsDigitalProduct = true;
            var p = b.CreateProduct($"P{i:000}", root, 20m);
            p.Url = $"/p{i}";
            p.Images = ["https://cdn.example.com/k.jpg"];
            var shape = $"{(root.IsDigitalProduct ? "digital " : "")}linked[{string.Join("", linked.Select(w => w.Name))}]";
            foreach (var w in whs.Where(_ => r.Next(5) > 1))
            {
                var pw = b.CreateProductWarehouse(p, w, r.Next(3) == 0 ? 0 : r.Next(1, 6), trackStock: r.Next(5) != 0, reservedStock: r.Next(3) == 0 ? r.Next(0, 8) : 0);
                pw.AllowBackorder = r.Next(4) == 0;
                pw.BackorderLimit = r.Next(2) == 0 ? r.Next(0, 6) : null;
                shape += $" {w.Name}(s{pw.Stock} r{pw.ReservedStock} t{pw.TrackStock} b{pw.AllowBackorder}/{pw.BackorderLimit})";
                if (i >= 200)
                {
                    reservedOfBundles.Add((pw, pw.ReservedStock));
                    pw.ReservedStock = 0;
                }
            }

            shapes[p.Id] = shape;
            all.Add(p);
        }

        await b.SaveChangesAsync();
        // Bundles of 1-2 components, also nested
        var bundles = new BundleTestCatalog(fixture);
        for (var i = 0; i < 40; i++)
        {
            var bundle = all[200 + i];
            if (bundle.ProductRoot.IsDigitalProduct) continue;
            var comps = Enumerable.Range(0, r.Next(1, 3)).Select(_ => all[r.Next(0, 200 + i)]).DistinctBy(p => p.Id).Select(p => (p, r.Next(1, 3))).ToArray();
            await bundles.SaveBundleAsync(bundle, comps);
            if (comps.All(c => c.p.ProductRoot.IsDigitalProduct || onlyDigital.Contains(c.p.Id))) onlyDigital.Add(bundle.Id);
            shapes[bundle.Id] = $"BUNDLE {shapes[bundle.Id]} of " + string.Join(" + ", comps.Select(c => $"{c.Item2}x{c.Item1.Name}{{{shapes[c.Item1.Id]}}}"));
        }

        foreach (var (row, reserved) in reservedOfBundles.Where(x => x.Reserved > 0))
        {
            await fixture.DbContext.ProductWarehouses
                .Where(pw => pw.ProductId == row.ProductId && pw.WarehouseId == row.WarehouseId)
                .ExecuteUpdateAsync(set => set.SetProperty(pw => pw.ReservedStock, reserved));
        }

        fixture.DbContext.ChangeTracker.Clear();
        IDisposable? active = null;
        Guid? storeId = null;
        if (restricted)
        {
            var stores = fixture.GetService<IMerchelloMultiStoreService>();
            await stores.EnsureDefaultStoreExistsAsync();
            var store = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "store-b", DisplayName = "B" })).ResultObject!;
            (await stores.SetStoreWarehousesAsync(store.Id, true, [whs[0].Id, whs[2].Id])).Success.ShouldBeTrue();
            active = fixture.GetService<IStoreContext>().BeginScope(store.Id, store.StoreKey, false, true);
            storeId = store.Id;
        }

        using var _ = active;
        var variants = (await fixture.GetService<IProductService>().GetVariantsByIds(all.Select(p => p.Id).ToList())).ToList();
        var warehouses = fixture.GetService<IWarehouseService>();
        async Task<(bool Any, bool Now)> SellAsync(Product v, string country)
        {
            if (v.ProductRoot.IsDigitalProduct) return (true, true);
            var s = await warehouses.SelectWarehouseForProduct(new SelectWarehouseForProductParameters { Product = v, ShippingAddress = new Address { CountryCode = country }, Quantity = 1 });
            return (s.Success, s.Success && !s.IsBackorder);
        }

        var checkout = new Dictionary<Guid, ((bool Any, bool Now) Us, (bool Any, bool Now) De)>();
        foreach (var v in variants) checkout[v.Id] = (await SellAsync(v, "US"), await SellAsync(v, "DE"));
        bool Any(Guid id) => checkout[id].Us.Any || checkout[id].De.Any;
        bool Now(Guid id) => checkout[id].Us.Now || checkout[id].De.Now;
        var problems = new List<string>();
        void Compare(string place, Func<Guid, bool> shown, Func<Guid, bool> expected, Func<Guid, bool>? isLeftOut = null)
        {
            foreach (var v in variants)
            {
                if (isLeftOut?.Invoke(v.Id) == true) continue;
                var (s, e) = (shown(v.Id), expected(v.Id));
                if (s != e) problems.Add($"{(e ? "HIDDEN BUT SELLABLE" : "SHOWN BUT REFUSED")} {place}: {(shapes[v.Id].StartsWith("digital") ? "digital with records" : shapes[v.Id].StartsWith("BUNDLE") ? "bundle" : shapes[v.Id].Contains("linked[]") ? "no linked warehouse" : "linked")}| {v.Name} {shapes[v.Id]}");
            }
        }

        var storefront = ActivatorUtilities.CreateInstance<StorefrontContextService>(fixture.ServiceProvider, Mock.Of<ICountryCurrencyMappingService>());
        foreach (var c in new[] { "US", "DE" })
        {
            var page = new Dictionary<Guid, bool>();
            foreach (var v in variants)
                page[v.Id] = (await storefront.GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters { Product = v, CountryCode = c, Quantity = 1 })).HasStock;
            Compare($"page {c}", id => page[id], id => c == "US" ? checkout[id].Us.Any : checkout[id].De.Any);
        }

        var catalog = fixture.GetService<IStorefrontCatalogService>();
        foreach (var sort in new[] { "name-asc", "price-asc" })
        {
            foreach (var only in new[] { true, false })
            {
                var names = new HashSet<string>();
                int page = 1, total = 0, seen = 0;
                while (true)
                {
                    var res = await catalog.GetProductsAsync(new CatalogQueryParameters { Page = page++, PageSize = 50, InStockOnly = only, SortBy = sort });
                    total = res.TotalItems;
                    seen += res.Items.Count();
                    names.UnionWith(res.Items.Where(i => only || i.InStock || i.IsBackorderAvailable).Select(i => i.Name));
                    if (!res.Items.Any()) break;
                }

                seen.ShouldBe(total);
                var byId = variants.ToDictionary(v => v.Id, v => names.Contains(v.Name!));
                Compare($"category {sort} filter={only}", id => byId[id], Any);
            }
        }

        var search = new DatabaseSearchProvider(fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), fixture.GetService<IMerchelloMultiStoreService>());
        var hits = new HashSet<string>();
        for (var page = 1; page < 6; page++)
            hits.UnionWith((await search.SearchAsync(new SearchQuery { StoreId = storeId, Page = page, PageSize = 100, InStockOnly = true })).Hits.Select(h => h.Name));
        var nameOf = variants.ToDictionary(v => v.Id, v => v.Name!);
        // Checkout goes by the bundle's own stock when it has only digital parts, search always shows it.
        Compare("search (immediate stock)", id => hits.Contains(nameOf[id]), Now, onlyDigital.Contains);

        var feedUs = await FeedAsync("US", storeId);
        Compare("feed US", id => feedUs.GetValueOrDefault(id, "missing") is not ("out_of_stock" or "missing"), id => checkout[id].Us.Any);

        if (!restricted)
        {
            var products = fixture.GetService<IProductService>();
            var outOf = new HashSet<Guid>();
            for (var page = 1; page < 20; page++)
            {
                var res = await products.QueryProducts(new ProductQueryParameters { CurrentPage = page, AmountPerPage = 100, StockStatusFilter = ProductStockStatusFilter.OutOfStock, AllVariants = true });
                foreach (var v in res.Items) outOf.Add(v.Id);
                if (!res.Items.Any()) break;
            }

            Compare("backoffice filter (bundles untracked)", id => !outOf.Contains(id), id => Now(id) || shapes[id].StartsWith("BUNDLE"));
        }

        output.WriteLine($"{variants.Count} variants, {variants.Count(v => Any(v.Id))} sellable");
        if (problems.Count > 0) throw new Xunit.Sdk.XunitException(string.Join("\n", problems.GroupBy(p => p[..p.IndexOf('|')]).Select(g => $"{g.Key} x{g.Count()}\n   " + string.Join("\n   ", g.Take(4).Select(x => x[(x.IndexOf('|') + 1)..])))));
    }

    private async Task<Dictionary<Guid, string>> FeedAsync(string country, Guid? storeId)
    {
        var registry = new Mock<IProductFeedResolverRegistry>();
        registry.Setup(x => x.GetResolvers()).Returns([]);
        var media = new Mock<IProductFeedMediaUrlResolver>();
        media.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? v) => v);
        var shipping = new Mock<IShippingProviderManager>();
        shipping.Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var generator = ActivatorUtilities.CreateInstance<GoogleProductFeedGenerator>(fixture.ServiceProvider, registry.Object, media.Object, shipping.Object);
        var feed = new ProductFeed { Id = Guid.NewGuid(), Name = "F", Slug = "f", IsEnabled = true, CountryCode = country, CurrencyCode = "USD", LanguageCode = "en", StoreId = storeId };
        XNamespace g = "http://base.google.com/ns/1.0";
        return XDocument.Parse((await generator.GenerateAsync(feed)).Xml).Descendants("item")
            .ToDictionary(i => Guid.Parse(i.Element(g + "id")!.Value), i => i.Element(g + "availability")!.Value);
    }
}
