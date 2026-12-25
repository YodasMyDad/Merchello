using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>Creates products and bundles, and reads their stored costs.</summary>
internal sealed class BundleTestCatalog(ServiceTestFixture fixture)
{
    public async Task<Product> CreateProductAsync(string name, decimal cost = 0m)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var builder = fixture.CreateDataBuilder();
        var key = Guid.NewGuid().ToString("N");
        var root = builder.CreateProductRoot(name, builder.CreateTaxGroup($"VAT {key}", 20m), builder.CreateProductType("Type", key));
        root.RootUrl = $"{name.ToLowerInvariant()}-{key}";
        var product = builder.CreateProduct(name, root, 100m);
        product.CostOfGoods = cost;
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return product;
    }

    public Task SaveBundleAsync(Product bundle, params (Product Component, int Quantity)[] components) =>
        SaveBundleAsync(bundle, BundleFulfilmentMode.ExplodeComponents, components.Select(c => (c.Component, c.Quantity, false)).ToArray());

    /// <summary>Saves the components in their own service scope, so that a test can save several bundles at once.</summary>
    public async Task SaveBundleAsync(Product bundle, BundleFulfilmentMode mode, params (Product Component, int Quantity, bool IsOptional)[] components)
    {
        using var scope = fixture.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<IProductBundleService>().SaveBundleConfigAsync(bundle.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = mode,
            Components = components
                .Select(c => new ProductBundleComponentInputDto { ComponentProductId = c.Component.Id, Quantity = c.Quantity, IsOptional = c.IsOptional })
                .ToList()
        });
        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(m => m.Message)));
    }

    /// <summary>Saves a cost the way the product editor does, in its own service scope.</summary>
    public async Task SaveCostAsync(Product product, decimal cost, Func<Product, string?>? checkBeforeSave = null)
    {
        using var scope = fixture.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<IProductService>().UpdateVariant(
            product.ProductRootId,
            product.Id,
            new UpdateVariantDto { CostOfGoods = cost, CheckBeforeSave = checkBeforeSave });
        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(m => m.Message)));
    }

    /// <summary>Writes a cost straight to the database, like data from before the costs were kept up to date.</summary>
    public async Task WriteStaleCostAsync(Product product, decimal cost)
    {
        await using var db = fixture.CreateDbContext();
        await db.Products.Where(p => p.Id == product.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.CostOfGoods, cost));
    }

    public async Task<List<decimal>> GetCostsAsync(params Product[] products)
    {
        await using var db = fixture.CreateDbContext();
        var ids = products.Select(p => p.Id).ToList();
        var costs = await db.Products.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.CostOfGoods);
        return ids.Select(id => costs[id]).ToList();
    }
}
