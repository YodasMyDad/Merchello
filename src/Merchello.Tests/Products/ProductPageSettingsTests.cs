using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>What the product editor sends for the product page is stored, for a new product too, and can be cleared again.</summary>
public class ProductPageSettingsTests : IClassFixture<ServiceTestFixture>
{
    private static readonly DateTime PublishAt = new(2030, 1, 2, 3, 4, 0, DateTimeKind.Utc);

    private readonly ServiceTestFixture _fixture;

    public ProductPageSettingsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IProductService ProductService => _fixture.GetService<IProductService>();

    [Fact]
    public async Task NewProduct_StoresEverythingFromTheCreatePage()
    {
        var root = await CreateAsync();

        root.Status.ShouldBe(ProductStatus.Draft);
        root.PublishAtUtc.ShouldBe(PublishAt);
        root.UnpublishAtUtc.ShouldBe(PublishAt.AddDays(1));
        root.Description.ShouldBe("<p>Warm</p>");
        root.RootUrl.ShouldBe("my-shirt");
        root.PageTitle.ShouldBe("Title");
        root.MetaDescription.ShouldBe("Meta");
        root.CanonicalUrl.ShouldBe("https://example.com/shirt");
        root.NoIndex.ShouldBeTrue();
        root.OpenGraphImage.ShouldBe("image");
        root.ViewAlias.ShouldBe("Shirt");
    }

    [Fact]
    public async Task NewProduct_WithoutPageSettings_GetsTheDefaults()
    {
        var root = await CreateAsync(r =>
        {
            r.RootUrl = " ";
            r.PageTitle = "";
            r.NoIndex = null;
            r.ViewAlias = null;
            r.Status = null;
        });

        root.RootUrl.ShouldBe("shirt");
        root.PageTitle.ShouldBeNull();
        root.NoIndex.ShouldBeFalse();
        root.ViewAlias.ShouldBeNull();
        root.Status.ShouldBe(ProductStatus.Active);
    }

    [Theory]
    [InlineData("../Shirt", null)]
    [InlineData(null, 256)]
    public async Task NewProduct_WithAValueThatCannotBeStored_IsRefused(string? viewAlias, int? imageLength)
    {
        var request = await RequestAsync();
        request.ViewAlias = viewAlias;
        request.OpenGraphImage = imageLength.HasValue ? new string('x', imageLength.Value) : null;

        (await ProductService.CreateProductRoot(request)).Success.ShouldBeFalse();

        await using var db = _fixture.CreateDbContext();
        (await db.RootProducts.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task ClearedField_IsRemoved_AndAClearedUrlIsGeneratedAgain()
    {
        var root = await CreateAsync(r => r.GoogleShoppingFeedCategory = "Clothing");

        (await ProductService.UpdateProductRoot(root.Id, new UpdateProductRootDto
        {
            RootUrl = "",
            Description = "",
            PageTitle = "",
            MetaDescription = "",
            CanonicalUrl = "",
            OpenGraphImage = "",
            GoogleShoppingFeedCategory = "",
            ViewAlias = ""
        })).Success.ShouldBeTrue();

        var saved = await ReadAsync(root.Id);
        saved.RootUrl.ShouldBe("shirt");
        saved.Description.ShouldBeNull();
        saved.PageTitle.ShouldBeNull();
        saved.MetaDescription.ShouldBeNull();
        saved.CanonicalUrl.ShouldBeNull();
        saved.OpenGraphImage.ShouldBeNull();
        saved.GoogleShoppingFeedCategory.ShouldBeNull();
        saved.ViewAlias.ShouldBeNull();
        saved.NoIndex.ShouldBeTrue("It was not sent.");
    }

    private async Task<ProductRoot> CreateAsync(Action<CreateProductRootDto>? change = null)
    {
        var request = await RequestAsync();
        change?.Invoke(request);
        var result = await ProductService.CreateProductRoot(request);
        result.Success.ShouldBeTrue(string.Join(" ", result.Messages.Select(m => m.Message)));
        return await ReadAsync(result.ResultObject!.Id);
    }

    private async Task<CreateProductRootDto> RequestAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var taxGroup = data.CreateTaxGroup();
        var productType = data.CreateProductType();
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return new CreateProductRootDto
        {
            RootName = "Shirt",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            Status = ProductStatus.Draft,
            PublishAtUtc = PublishAt.ToLocalTime(),
            UnpublishAtUtc = PublishAt.AddDays(1),
            Description = "<p>Warm</p>",
            RootUrl = "my-shirt",
            PageTitle = "Title",
            MetaDescription = "Meta",
            CanonicalUrl = "https://example.com/shirt",
            NoIndex = true,
            OpenGraphImage = "image",
            ViewAlias = "Shirt"
        };
    }

    private async Task<ProductRoot> ReadAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == id);
    }
}
