using Merchello.Core.Data;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Products;

[Collection("Integration Tests")]
public class ProductInputValidationTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IProductService _productService;
    private readonly IProductFilterService _filterService;
    private readonly TestDataBuilder _dataBuilder;

    public ProductInputValidationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _productService = _fixture.GetService<IProductService>();
        _filterService = new ProductFilterService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFilterGroupFactory(),
            new ProductFilterFactory(),
            new Mock<ILogger<ProductFilterService>>().Object);
        _dataBuilder = _fixture.CreateDataBuilder();
    }

    [Theory]
    [InlineData("color", true)]
    [InlineData("size_eu-1", true)]
    [InlineData("Size-2026", true)]
    [InlineData("color'];alert(1)//", false)]
    [InlineData("color with spaces", false)]
    [InlineData("a\"b", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidOptionAlias_EnforcesStrictSlugFormat(string? alias, bool expected)
    {
        ProductInputValidation.IsValidOptionAlias(alias).ShouldBe(expected);
    }

    [Theory]
    [InlineData("Size (EU)", "size-eu")]
    [InlineData("Women's Size", "women-s-size")]
    [InlineData("Color / Pattern", "color-pattern")]
    [InlineData("!!!", null)]
    [InlineData("", null)]
    public void SlugifyOptionAlias_ProducesSafeOptionAliases(string input, string? expected)
    {
        var result = ProductInputValidation.SlugifyOptionAlias(input);
        result.ShouldBe(expected);
        if (result is not null)
        {
            ProductInputValidation.IsValidOptionAlias(result).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData("#fff", true)]
    [InlineData("#ffff", true)]
    [InlineData("#ff00aa", true)]
    [InlineData("#ff00aa80", true)]
    [InlineData(" #123456 ", true)]
    [InlineData("#fff;background-image:url(https://evil.test)", false)]
    [InlineData("red", false)]
    [InlineData("#12", false)]
    [InlineData("#12345", false)]
    [InlineData("#1234567", false)]
    [InlineData("#123456789", false)]
    [InlineData("expression(alert(1))", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidCssHexColor_EnforcesStrictHexAllowList(string? input, bool expected)
    {
        ProductInputValidation.IsValidCssHexColor(input).ShouldBe(expected);
    }

    [Fact]
    public void SanitizeCssHexColor_ReturnsFallbackForCssInjectionPayload()
    {
        ProductInputValidation.SanitizeCssHexColor("#fff;position:fixed;inset:0").ShouldBe("#ccc");
        ProductInputValidation.SanitizeCssHexColor(" #00ff00 ").ShouldBe("#00ff00");
    }

    [Fact]
    public async Task SaveProductOptions_RejectsMaliciousOptionAlias()
    {
        var product = _dataBuilder.CreateProduct("T-Shirt");
        await _dataBuilder.SaveChangesAsync();

        var result = await _productService.SaveProductOptions(
            product.ProductRootId,
            [
                new SaveProductOptionDto
                {
                    Name = "Color",
                    Alias = "color'];alert(1)//",
                    IsVariant = true,
                    Values = [new SaveOptionValueDto { Name = "Red", HexValue = "#ff0000" }]
                }
            ]);

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("alias", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveProductOptions_RejectsInvalidCssHexValue()
    {
        var product = _dataBuilder.CreateProduct("Hoodie");
        await _dataBuilder.SaveChangesAsync();

        var result = await _productService.SaveProductOptions(
            product.ProductRootId,
            [
                new SaveProductOptionDto
                {
                    Name = "Color",
                    Alias = "color",
                    IsVariant = true,
                    Values =
                    [
                        new SaveOptionValueDto
                        {
                            Name = "Red",
                            HexValue = "#ff0000;background-image:url(https://evil.test)"
                        }
                    ]
                }
            ]);

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("hex", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ProductFilterService_CreateAndUpdateFilter_RejectsInvalidHexColour()
    {
        var groupResult = await _filterService.CreateFilterGroup("Color");
        groupResult.Success.ShouldBeTrue();

        var badCreate = await _filterService.CreateFilter(new CreateFilterParameters
        {
            FilterGroupId = groupResult.ResultObject!.Id,
            Name = "Malicious",
            HexColour = "#fff;position:fixed;inset:0"
        });
        badCreate.Success.ShouldBeFalse();

        var goodCreate = await _filterService.CreateFilter(new CreateFilterParameters
        {
            FilterGroupId = groupResult.ResultObject!.Id,
            Name = "Crimson",
            HexColour = " #dc143c "
        });
        goodCreate.Success.ShouldBeTrue();
        goodCreate.ResultObject!.HexColour.ShouldBe("#dc143c");

        var badUpdate = await _filterService.UpdateFilter(new UpdateFilterParameters
        {
            FilterId = goodCreate.ResultObject.Id,
            HexColour = "url(https://evil.test)"
        });
        badUpdate.Success.ShouldBeFalse();
    }
}
