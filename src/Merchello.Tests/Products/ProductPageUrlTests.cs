using Merchello.Core.DataSync.Models;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// The URL of a product is looked up in lower case and without slashes at its ends. It is stored that way, and every
/// product has one of its own, so each product page can be opened.
/// </summary>
[Collection("Integration Tests")]
public class ProductPageUrlTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly Guid _taxGroupId;
    private readonly Guid _productTypeId;

    public ProductPageUrlTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var builder = _fixture.CreateDataBuilder();
        _taxGroupId = builder.CreateTaxGroup("Standard", 20m).Id;
        _productTypeId = builder.CreateProductType("Shirts", "shirts").Id;
        builder.SaveChangesAsync().GetAwaiter().GetResult();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task ProductsWithTheSameName_EachHaveAPage()
    {
        var first = await CreatedAsync("Classic T-Shirt");
        var second = await CreatedAsync("Classic T-Shirt");
        var third = await CreatedAsync("Classic T-Shirt");

        new[] { first, second, third }.Select(product => product.RootUrl).ShouldBe(["classic-t-shirt", "classic-t-shirt-2", "classic-t-shirt-3"]);
        foreach (var product in new[] { first, second, third })
        {
            (await Products.GetByRootUrlAsync(product.RootUrl!))!.Id.ShouldBe(product.Id);
        }
    }

    /// <summary>These names have no letter that a generated URL can hold.</summary>
    [Fact]
    public async Task NamesInAnotherScript_HaveAPageToo()
    {
        var shirt = await CreatedAsync("シャツ");
        var hat = await CreatedAsync("帽子 帽子");

        (await Products.GetByRootUrlAsync(shirt.RootUrl!))!.Id.ShouldBe(shirt.Id);
        (await Products.GetByRootUrlAsync(hat.RootUrl!))!.Id.ShouldBe(hat.Id);
        new[] { shirt.RootUrl, hat.RootUrl }.ShouldBe(["product", "product-2"]);
    }

    [Theory]
    [InlineData("/My-Shirt/", "my-shirt")]
    [InlineData("  my-shirt ", "my-shirt")]
    [InlineData("/Shirts/Blue/", "shirts/blue")]
    [InlineData("chemise-été", "chemise-été")]
    public async Task TypedUrl_IsStoredTheWayItIsLookedUp(string typed, string stored)
    {
        var created = await CreatedAsync("Shirt", typed);
        created.RootUrl.ShouldBe(stored);
        (await Products.GetByRootUrlAsync(stored))!.Id.ShouldBe(created.Id);

        await UpdatedAsync(created, "something-else");
        (await UpdatedAsync(created, typed)).RootUrl.ShouldBe(stored);
        (await Products.GetByRootUrlAsync(stored))!.Id.ShouldBe(created.Id);
    }

    [Theory]
    [InlineData("my-shirt")]
    [InlineData("/My-Shirt/")]
    public async Task UrlOfAnotherProduct_IsRefused_AndNothingIsSaved(string typed)
    {
        await CreatedAsync("My Shirt");
        var other = await CreatedAsync("Other");

        var created = await CreateAsync("New", typed);
        var updated = await Products.UpdateProductRoot(other.Id, new UpdateProductRootDto { RootName = "Changed", RootUrl = typed });

        Error(created).ShouldContain("my-shirt");
        Error(updated).ShouldContain("my-shirt");
        await using var db = _fixture.CreateDbContext();
        (await db.RootProducts.OrderBy(root => root.RootUrl).Select(root => new { root.RootName, root.RootUrl }).ToListAsync())
            .Select(root => $"{root.RootName}: {root.RootUrl}").ShouldBe(["My Shirt: my-shirt", "Other: other"]);
    }

    [Theory]
    [InlineData("https://shop.example/my-shirt")]
    [InlineData("my-shirt?colour=blue")]
    [InlineData("shirts/../my-shirt")]
    public async Task UrlThatNoRequestCanHave_IsRefused(string typed)
    {
        var product = await CreatedAsync("Shirt");

        Error(await CreateAsync("New", typed)).ShouldContain(typed);
        Error(await Products.UpdateProductRoot(product.Id, new UpdateProductRootDto { RootUrl = typed })).ShouldContain(typed);
    }

    /// <summary>A cleared URL is made from the name again.</summary>
    [Fact]
    public async Task ClearedUrl_GetsANumberWhenTheNameIsTaken()
    {
        await CreatedAsync("Shirt");
        var second = await CreatedAsync("Shirt", "blue-shirt");

        (await UpdatedAsync(second, "")).RootUrl.ShouldBe("shirt-2");
        (await UpdatedAsync(second, " ")).RootUrl.ShouldBe("shirt-2");
        (await UpdatedAsync(second, "/")).RootUrl.ShouldBe("shirt-2");
    }

    /// <summary>Two products got the same URL from an earlier version. Both can still be edited.</summary>
    [Fact]
    public async Task ProductsThatShareAUrlAlready_CanStillBeSaved()
    {
        await CreatedAsync("Shirt");
        var second = await CreatedAsync("Shirt");
        await _fixture.DbContext.RootProducts.ExecuteUpdateAsync(set => set.SetProperty(root => root.RootUrl, "shirt"));
        _fixture.DbContext.ChangeTracker.Clear();

        var saved = await Products.UpdateProductRoot(second.Id, new UpdateProductRootDto { RootName = "Blue shirt", RootUrl = "shirt" });

        saved.Success.ShouldBeTrue(saved.Messages.FirstOrDefault()?.Message);
        (saved.ResultObject!.RootName, saved.ResultObject.RootUrl).ShouldBe(("Blue shirt", "shirt"));
        (await UpdatedAsync(second, "blue-shirt")).RootUrl.ShouldBe("blue-shirt");
    }

    /// <summary>
    /// An earlier version saved URLs that this one refuses. The page of the product sends its URL with every change, so a
    /// new price must not need a new URL.
    /// </summary>
    [Theory]
    [InlineData("/my-shirt")]
    [InlineData("My-Shirt")]
    [InlineData("shirts:blue")]
    [InlineData("shirt..blue")]
    [InlineData("what-is-it?")]
    public async Task UrlOfAnEarlierVersionThatIsRefusedNow_StaysWhileOtherThingsAreSaved(string stored)
    {
        await CreatedAsync("My Shirt");
        var product = await CreatedAsync("Shirt");
        await _fixture.DbContext.RootProducts.Where(root => root.Id == product.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(root => root.RootUrl, stored));
        _fixture.DbContext.ChangeTracker.Clear();

        var saved = await Products.UpdateProductRoot(product.Id, new UpdateProductRootDto { RootName = "Blue shirt", RootUrl = stored });

        saved.Success.ShouldBeTrue(saved.Messages.FirstOrDefault()?.Message);
        (saved.ResultObject!.RootName, saved.ResultObject.RootUrl).ShouldBe(("Blue shirt", stored));
        saved.Messages.ShouldHaveSingleItem().ResultMessageType.ShouldBe(ResultMessageType.Warning);
    }

    /// <summary>
    /// A request finds the URL of a product before a translated one, and only one product per language. The other product
    /// would have no page.
    /// </summary>
    [Theory]
    [InlineData("shirt")]
    [InlineData("/Shirt/")]
    [InlineData("chemise")]
    [InlineData("chemise?couleur=bleu")]
    public async Task TranslatedUrlThatLeadsToAnotherProduct_IsRefused_AndNothingIsSaved(string typed)
    {
        var shirt = await CreatedAsync("Shirt");
        (await TranslateAsync(shirt, "fr", "chemise")).Success.ShouldBeTrue();
        var other = await CreatedAsync("Other");

        var saved = await TranslateAsync(other, "fr", typed);

        saved.Success.ShouldBeFalse();
        saved.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain(typed.Trim('/').ToLowerInvariant());
        await using var db = _fixture.CreateDbContext();
        (await db.ProductRootTranslations.SingleAsync()).ProductRootId.ShouldBe(shirt.Id);
    }

    [Theory]
    [InlineData("de", "chemise")]
    [InlineData("fr", "other")]
    [InlineData("fr", "vêtements/chemise-été")]
    [InlineData("fr", null)]
    public async Task TranslatedUrlThatOnlyThisProductHas_IsSaved(string culture, string? url)
    {
        (await TranslateAsync(await CreatedAsync("Shirt"), "fr", "chemise")).Success.ShouldBeTrue();
        var other = await CreatedAsync("Other");

        var saved = await TranslateAsync(other, culture, url);

        saved.Success.ShouldBeTrue(saved.Messages.FirstOrDefault()?.Message);
        (await TranslateAsync(other, culture, url)).Success.ShouldBeTrue("nothing changed");
        await using var db = _fixture.CreateDbContext();
        (await db.ProductRootTranslations.SingleAsync(t => t.ProductRootId == other.Id)).RootUrl.ShouldBe(url);
    }

    [Fact]
    public async Task TranslatedUrlOfAnotherProduct_IsNotFreeForAProductEither()
    {
        var shirt = await CreatedAsync("Shirt");
        (await TranslateAsync(shirt, "fr", "chemise")).Success.ShouldBeTrue();

        Error(await CreateAsync("New", "chemise")).ShouldContain("chemise");
        (await CreatedAsync("Chemise")).RootUrl.ShouldBe("chemise-2");
        (await UpdatedAsync(shirt, "chemise")).RootUrl.ShouldBe("chemise", "it is its own");
    }

    /// <summary>An earlier version saved these. The name of the product can still be translated.</summary>
    [Theory]
    [InlineData("shirt")]
    [InlineData("chemise?bleu")]
    public async Task TranslatedUrlOfAnEarlierVersionThatIsRefusedNow_StaysWhileOtherThingsAreSaved(string stored)
    {
        await CreatedAsync("Shirt");
        var other = await CreatedAsync("Other");
        (await TranslateAsync(other, "fr", "autre")).Success.ShouldBeTrue();
        await _fixture.DbContext.ProductRootTranslations.ExecuteUpdateAsync(set => set.SetProperty(t => t.RootUrl, stored));
        _fixture.DbContext.ChangeTracker.Clear();

        var saved = await TranslateAsync(other, "fr", stored, "Chemise bleue");

        saved.Success.ShouldBeTrue(saved.Messages.FirstOrDefault()?.Message);
        await using var db = _fixture.CreateDbContext();
        var translation = await db.ProductRootTranslations.SingleAsync();
        (translation.RootName, translation.RootUrl).ShouldBe(("Chemise bleue", stored));
    }

    /// <summary>
    /// The import gives products the URL of the old shop. Another product has it already, so this one keeps its own, and
    /// everything else in the file is saved.
    /// </summary>
    [Fact]
    public async Task Import_LeavesTheUrlOfAnotherProductAlone_AndSaysSo()
    {
        var mug = await CreatedAsync("Mug", sku: "MUG-1");
        var other = await CreatedAsync("Other", "products/mug");

        var run = await new DataSyncTestRunner(_fixture).ImportAsync(
            DataSyncEntityType.Products,
            "Handle,Title,Vendor,Variant SKU,Variant Price\nmug,Mug,Pottery Ltd,MUG-1,10\n",
            options =>
            {
                options.UpdateMode = DataSyncUpdateMode.CreateAndUpdate;
                options.AllowUrlChangeOnUpdate = true;
                options.UrlMode = DataSyncUrlMode.PreserveSourcePrefix;
            });

        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncIssues.Where(issue => issue.RunId == run.Id).Select(issue => issue.Message).ToListAsync())
            .ShouldHaveSingleItem().ShouldContain("products/mug");
        var roots = await db.RootProducts.ToDictionaryAsync(root => root.Id);
        (roots[mug.Id].RootUrl, roots[mug.Id].Vendor).ShouldBe(("mug", "Pottery Ltd"));
        roots[other.Id].RootUrl.ShouldBe("products/mug");
    }

    [Fact]
    public async Task Import_StoresTheUrlTheWayItIsLookedUp()
    {
        await new DataSyncTestRunner(_fixture).ImportAsync(
            DataSyncEntityType.Products,
            "Handle,Title,Vendor,Variant SKU,Variant Price\nMy-Mug,Mug,Pottery Ltd,MUG-1,10\n");

        await using var db = _fixture.CreateDbContext();
        (await db.RootProducts.Select(root => root.RootUrl).SingleAsync()).ShouldBe("products/my-mug");
    }

    private IProductService Products => _fixture.GetService<IProductService>();

    private Task<CrudResult<ProductRootTranslationDto>> TranslateAsync(ProductRoot product, string culture, string? url, string? name = null) =>
        _fixture.GetService<ICatalogLocalizationService>().SaveProductRootTranslationAsync(
            new ProductRootTranslationDto { ProductRootId = product.Id, Culture = culture, RootName = name, RootUrl = url });

    private Task<CrudResult<ProductRoot>> CreateAsync(string name, string? url = null, string? sku = null) =>
        Products.CreateProductRoot(new CreateProductRootDto
        {
            RootName = name,
            RootUrl = url,
            TaxGroupId = _taxGroupId,
            ProductTypeId = _productTypeId,
            DefaultVariant = new CreateVariantDto { Name = name, Sku = sku ?? Guid.NewGuid().ToString("N"), Price = 10m }
        });

    private async Task<ProductRoot> CreatedAsync(string name, string? url = null, string? sku = null)
    {
        var result = await CreateAsync(name, url, sku);
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private async Task<ProductRoot> UpdatedAsync(ProductRoot product, string url)
    {
        var result = await Products.UpdateProductRoot(product.Id, new UpdateProductRootDto { RootUrl = url });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private static string Error(CrudResult<ProductRoot> result)
    {
        result.Success.ShouldBeFalse();
        return result.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull();
    }
}
