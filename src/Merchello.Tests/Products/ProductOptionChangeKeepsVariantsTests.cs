using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Adding or removing an option must not reset the variants that a product already has.
/// </summary>
public class ProductOptionChangeKeepsVariantsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ProductOptionChangeKeepsVariantsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IProductService ProductService => _fixture.GetService<IProductService>();

    [Fact]
    public async Task FirstOption_KeepsTheProductAsTheFirstVariant()
    {
        var rootId = await CreateProductAsync();
        var before = (await VariantsAsync(rootId)).Single();

        await SaveOptionsAsync(rootId, Option("Size", 0, "Small", "Large"));

        var variants = await VariantsAsync(rootId);
        variants.Select(v => v.Name).ShouldBe(["Large", "Small"]);
        var small = variants.Single(v => v.Name == "Small");
        ShouldHaveTheSameData(small, before);
        small.Default.ShouldBeTrue();
        small.VariantOptionsKey.ShouldNotBeNullOrEmpty();
        var large = variants.Single(v => v.Name == "Large");
        large.Default.ShouldBeFalse();
        large.Sku.ShouldNotBe(small.Sku);
        large.Price.ShouldBe(before.Price);
        var stock = large.ProductWarehouses.Single();
        stock.Stock.ShouldBe(0);
        stock.ReservedStock.ShouldBe(0);
        stock.TrackStock.ShouldBeTrue();
        stock.ReorderPoint.ShouldBe(3);
        stock.AllowBackorder.ShouldBeTrue();
        stock.BackorderLimit.ShouldBe(9);
    }

    [Fact]
    public async Task AddedOption_KeepsEveryVariant_AndCreatesOnlyTheMissingOnes()
    {
        var (rootId, options) = await CreateSizesAsync();
        var before = await VariantsAsync(rootId);

        await SaveOptionsAsync(rootId, [.. options, Option("Colour", 1, "Red", "Blue")]);

        var after = await VariantsAsync(rootId);
        after.Select(v => v.Name).ShouldBe(["Large - Blue", "Large - Red", "Small - Blue", "Small - Red"]);
        foreach (var size in new[] { "Small", "Large" })
        {
            var old = before.Single(v => v.Name == size);
            ShouldHaveTheSameData(after.Single(v => v.Name == $"{size} - Red"), old);
            var added = after.Single(v => v.Name == $"{size} - Blue");
            added.Price.ShouldBe(old.Price);
            added.AvailableForPurchase.ShouldBe(old.AvailableForPurchase);
            added.CanPurchase.ShouldBe(old.CanPurchase);
            added.ProductWarehouses.Single().Stock.ShouldBe(0);
        }

        after.Count(v => v.Default).ShouldBe(1);
        after.Select(v => v.Sku).Distinct().Count().ShouldBe(4);
        after.Select(v => v.Url).Distinct().Count().ShouldBe(4);
    }

    [Fact]
    public async Task RemovedOption_KeepsOneVariantForEachRemainingCombination()
    {
        var (rootId, options) = await CreateSizesAsync();
        options = await SaveOptionsAsync(rootId, [.. options, Option("Colour", 1, "Red", "Blue")]);
        var before = await VariantsAsync(rootId);

        await SaveOptionsAsync(rootId, options[0]);

        var after = await VariantsAsync(rootId);
        after.Select(v => v.Name).ShouldBe(["Large", "Small"]);
        ShouldHaveTheSameData(after.Single(v => v.Name == "Small"), before.Single(v => v.Default));
        before.Where(v => v.Name!.StartsWith("Large")).Select(v => v.Id).ShouldContain(after.Single(v => v.Name == "Large").Id);
    }

    [Fact]
    public async Task OptionRemovedAndAddedAgain_GivesEveryVariantItsOwnSkuAndUrl()
    {
        var (rootId, options) = await CreateSizesAsync();
        options = await SaveOptionsAsync(rootId, [.. options, Option("Colour", 1, "Red", "Blue")]);
        options = await SaveOptionsAsync(rootId, options[0]);

        await SaveOptionsAsync(rootId, [.. options, Option("Colour", 1, "Blue", "Red")]);

        var after = await VariantsAsync(rootId);
        after.Count.ShouldBe(4);
        after.Select(v => v.Sku).Distinct().Count().ShouldBe(4);
        after.Select(v => v.Url).Distinct().Count().ShouldBe(4);
    }

    [Fact]
    public async Task ValueDeletedTogetherWithAnAddedOption_RemovesOnlyItsVariant()
    {
        var (rootId, options) = await CreateSizesAsync();
        var before = await VariantsAsync(rootId);
        options[0].Values.RemoveAll(v => v.Name == "Small");

        await SaveOptionsAsync(rootId, [.. options, Option("Colour", 1, "Red", "Blue")]);

        var after = await VariantsAsync(rootId);
        after.Select(v => v.Name).ShouldBe(["Large - Blue", "Large - Red"]);
        ShouldHaveTheSameData(after.Single(v => v.Name == "Large - Red"), before.Single(v => v.Name == "Large"));
        after.Count(v => v.Default).ShouldBe(1);
    }

    [Fact]
    public async Task VariantOptionTurnedIntoAnAddOn_KeepsTheDefaultVariant()
    {
        var (rootId, options) = await CreateSizesAsync();
        options = await SaveOptionsAsync(rootId, [.. options, Option("Colour", 1, "Red", "Blue")]);
        var before = await VariantsAsync(rootId);
        options[1].IsVariant = false;

        await SaveOptionsAsync(rootId, [.. options]);

        var after = await VariantsAsync(rootId);
        after.Select(v => v.Name).ShouldBe(["Large", "Small"]);
        ShouldHaveTheSameData(after.Single(v => v.Default), before.Single(v => v.Default));
    }

    [Fact]
    public async Task AddedOption_KeepsANameThatWasTypedIn()
    {
        var (rootId, options) = await CreateSizesAsync();
        await _fixture.DbContext.Products.Where(p => p.ProductRootId == rootId && p.Name == "Small")
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, "Children"));

        await SaveOptionsAsync(rootId, [.. options, Option("Colour", 1, "Red", "Blue")]);

        (await VariantsAsync(rootId)).Select(v => v.Name).ShouldBe(["Children", "Large - Blue", "Large - Red", "Small - Blue"]);
    }

    [Fact]
    public async Task RenamedValue_RenamesItsVariants_ButNotANameThatWasTypedIn()
    {
        var rootId = await CreateProductAsync();
        var options = await SaveOptionsAsync(rootId, Option("Colour", 0, "Red", "Blue"), Option("Size", 1, "S", "M"));
        await using (var db = _fixture.CreateDbContext())
        {
            await db.Products.Where(p => p.ProductRootId == rootId && p.Name == "Red - M").ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, "The red one"));
        }

        var before = await VariantsAsync(rootId);
        options[0].Values.Single(v => v.Name == "Red").Name = "Crimson";
        options = await SaveOptionsAsync(rootId, [.. options]);

        var renamed = await VariantsAsync(rootId);
        renamed.Select(v => v.Name).ShouldBe(["Blue - M", "Blue - S", "Crimson - S", "The red one"]);
        renamed.Select(v => (v.Id, v.Sku, v.Url)).ShouldBe(before.Select(v => (v.Id, v.Sku, v.Url)), ignoreOrder: true);

        await SaveOptionsAsync(rootId, [.. options, Option("Fit", 2, "Slim")]);

        (await VariantsAsync(rootId)).Select(v => v.Name).ShouldBe(["Blue - M - Slim", "Blue - S - Slim", "Crimson - S - Slim", "The red one"]);
    }

    [Fact]
    public async Task ValueRenamedTogetherWithAnAddedOption_GivesEveryVariantTheNewName()
    {
        var rootId = await CreateProductAsync();
        var options = await SaveOptionsAsync(rootId, Option("Colour", 0, "Red", "Blue"));
        options[0].Values.Single(v => v.Name == "Red").Name = "Crimson";

        await SaveOptionsAsync(rootId, [.. options, Option("Size", 1, "S", "M")]);

        (await VariantsAsync(rootId)).Select(v => v.Name).ShouldBe(["Blue - M", "Blue - S", "Crimson - M", "Crimson - S"]);
    }

    /// <summary>The variant that stayed still has the SKU that would be made for the new one.</summary>
    [Fact]
    public async Task AddedValue_IsNotRefused_ForASkuOfTheProductItself()
    {
        var rootId = await CreateProductAsync();
        var options = await SaveOptionsAsync(rootId, Option("Colour", 0, "Red", "Blue"), Option("Size", 1, "S", "M"));
        options = await SaveOptionsAsync(rootId, options[0]);
        options = await SaveOptionsAsync(rootId, options[0], Option("Size", 1, "S"));
        options[1].Values.Add(new SaveOptionValueDto { Name = "M", SortOrder = 1 });

        await SaveOptionsAsync(rootId, [.. options]);

        var variants = await VariantsAsync(rootId);
        variants.Select(v => v.Name).ShouldBe(["Blue - M", "Blue - S", "Red - M", "Red - S"]);
        variants.Select(v => v.Sku).Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(4);
        variants.Select(v => v.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(4);
    }

    [Fact]
    public async Task AssignedVariant_GoesOnAsTheGivenCombination()
    {
        var (rootId, options) = await CreateSizesAsync();
        var before = await VariantsAsync(rootId);
        var small = before.Single(v => v.Name == "Small");

        var result = await ProductService.SaveProductOptions(new SaveProductOptionsParameters
        {
            ProductRootId = rootId,
            Options = [.. options, Option("Colour", 1, "Red", "Blue")],
            VariantAssignments =
            [
                new ProductVariantAssignment { ValueNames = ["Small", "Red"] },
                new ProductVariantAssignment { ValueNames = ["Small", "Blue"], VariantId = small.Id }
            ],
            RemovableVariantIds = []
        });

        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        var after = await VariantsAsync(rootId);
        after.Single(v => v.Name == "Small - Blue").Id.ShouldBe(small.Id);
        before.ShouldNotContain(v => v.Id == after.Single(a => a.Name == "Small - Red").Id);
        after.Single(v => v.Name == "Large - Red").Id.ShouldBe(before.Single(v => v.Name == "Large").Id);
    }

    [Fact]
    public async Task SaveThatWouldDeleteAnUnexpectedVariant_SavesNothing()
    {
        var (rootId, options) = await CreateSizesAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var result = await ProductService.SaveProductOptions(new SaveProductOptionsParameters
        {
            ProductRootId = rootId,
            Options = [.. options, Option("Colour", 1, "Red")],
            VariantAssignments = [new ProductVariantAssignment { ValueNames = ["Small", "Red"] }],
            RemovableVariantIds = []
        });

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message!.Contains("would delete"));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task AddedOption_WithASkuOfAnotherProduct_SavesNothing()
    {
        var (rootId, options) = await CreateSizesAsync();
        var before = await VariantsAsync(rootId);
        var data = _fixture.CreateDataBuilder();
        data.CreateProduct("Other", data.CreateProductRoot("Other")).Sku = "SHIRT-SMALL-BLUE";
        await data.SaveChangesAsync();

        var result = await ProductService.SaveProductOptions(rootId, [.. options, Option("Colour", 1, "Red", "Blue")]);

        result.Success.ShouldBeFalse();
        var after = await VariantsAsync(rootId);
        after.Select(v => (v.Id, v.Name, v.Sku)).ShouldBe(before.Select(v => (v.Id, v.Name, v.Sku)));
    }

    [Fact]
    public async Task AddedValue_TakesTheBackorderSettingsOfTheDefaultVariant()
    {
        var (rootId, options) = await CreateSizesAsync();
        options[0].Values.Add(new SaveOptionValueDto { Name = "Medium", SortOrder = 5 });

        await SaveOptionsAsync(rootId, [.. options]);

        var stock = (await VariantsAsync(rootId)).Single(v => v.Name == "Medium").ProductWarehouses.Single();
        stock.AllowBackorder.ShouldBeTrue();
        stock.BackorderLimit.ShouldBe(9);
    }

    private static void ShouldHaveTheSameData(Product actual, Product expected)
    {
        actual.Id.ShouldBe(expected.Id);
        actual.Sku.ShouldBe(expected.Sku);
        actual.Gtin.ShouldBe(expected.Gtin);
        actual.Price.ShouldBe(expected.Price);
        actual.AvailableForPurchase.ShouldBe(expected.AvailableForPurchase);
        actual.CanPurchase.ShouldBe(expected.CanPurchase);
        actual.ProductWarehouses.Select(w => (w.WarehouseId, w.Stock, w.ReservedStock))
            .ShouldBe(expected.ProductWarehouses.Select(w => (w.WarehouseId, w.Stock, w.ReservedStock)));
    }

    private async Task<Guid> CreateProductAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Shirt");
        var product = data.CreateProduct("Shirt", root, price: 10m);
        product.Sku = "MY-SHIRT";
        product.Gtin = "5012345678900";
        var stock = data.CreateProductWarehouse(product, data.CreateWarehouse("Main"), stock: 12);
        stock.TrackStock = true;
        stock.ReservedStock = 2;
        stock.ReorderPoint = 3;
        stock.AllowBackorder = true;
        stock.BackorderLimit = 9;
        await data.SaveChangesAsync();
        return root.Id;
    }

    /// <summary>
    /// Small is the default and in stock, Large has its own price and SKU and is not for sale.
    /// </summary>
    private async Task<(Guid RootId, List<SaveProductOptionDto> Options)> CreateSizesAsync()
    {
        var rootId = await CreateProductAsync();
        var options = await SaveOptionsAsync(rootId, Option("Size", 0, "Small", "Large"));
        _fixture.DbContext.ChangeTracker.Clear();
        var variants = await _fixture.DbContext.Products.Include(p => p.ProductWarehouses)
            .Where(p => p.ProductRootId == rootId).ToListAsync();
        var small = variants.Single(v => v.Name == "Small");
        small.Sku = "MY-SMALL";
        small.Gtin = "111";
        small.ProductWarehouses.Single().Stock = 12;
        small.ProductWarehouses.Single().ReservedStock = 2;
        var large = variants.Single(v => v.Name == "Large");
        large.Sku = "MY-LARGE";
        large.Gtin = "222";
        large.Price = 20m;
        large.AvailableForPurchase = false;
        large.CanPurchase = false;
        large.ProductWarehouses.Single().Stock = 5;
        await _fixture.DbContext.SaveChangesAsync();
        return (rootId, options);
    }

    private async Task<List<Product>> VariantsAsync(Guid rootId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return (await _fixture.DbContext.Products.AsNoTracking().Include(p => p.ProductWarehouses)
                .Where(p => p.ProductRootId == rootId).ToListAsync())
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    private async Task<List<SaveProductOptionDto>> SaveOptionsAsync(Guid rootId, params SaveProductOptionDto[] options)
    {
        var result = await ProductService.SaveProductOptions(rootId, [.. options]);
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        return result.ResultObject!.OrderBy(o => o.SortOrder).Select(o => new SaveProductOptionDto
        {
            Id = o.Id,
            Name = o.Name!,
            SortOrder = o.SortOrder,
            IsVariant = o.IsVariant,
            Values = o.ProductOptionValues.Select(v => new SaveOptionValueDto { Id = v.Id, Name = v.Name!, SortOrder = v.SortOrder }).ToList()
        }).ToList();
    }

    private static SaveProductOptionDto Option(string name, int sortOrder, params string[] values) => new()
    {
        Name = name,
        SortOrder = sortOrder,
        IsVariant = true,
        Values = values.Select((v, i) => new SaveOptionValueDto { Name = v, SortOrder = i }).ToList()
    };
}
