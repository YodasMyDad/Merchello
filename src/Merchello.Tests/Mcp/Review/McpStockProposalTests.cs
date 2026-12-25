using System.Text.Json;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// Stock changes from proposals keep the reorder point and the orders that were placed in the meantime.
/// </summary>
[Collection("Integration Tests")]
public class McpStockProposalTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public McpStockProposalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData("set", 30, 30)]
    [InlineData("delta", -4, 46)]
    public async Task BulkStockChange_KeepsReorderPointAndBackorders(string mode, int quantity, int expected)
    {
        var (product, warehouse) = await CreateProductAsync();
        var engine = new McpProposalTestEngine(_fixture, [BulkHandler(_fixture.GetService<IWarehouseService>())]);

        await ApplyAsync(engine, McpActionKind.BulkCatalogUpdate, new
        {
            productIds = new[] { product.Id },
            stockAdjustment = new { warehouseId = warehouse.Id, mode, quantity }
        });

        await ShouldHaveStockAsync(product, expected);
    }

    [Fact]
    public async Task ProductStockUpdate_KeepsReorderPointAndBackorders()
    {
        var (product, warehouse) = await CreateProductAsync();
        var engine = new McpProposalTestEngine(_fixture, [UpdateHandler()]);

        await ApplyAsync(engine, McpActionKind.UpdateProduct, new
        {
            productRootId = product.ProductRootId,
            variantUpdates = new[] { new { variantId = product.Id, stockUpdates = new[] { new { warehouseId = warehouse.Id, stock = 12 } } } }
        });

        await ShouldHaveStockAsync(product, 12);
    }

    [Fact]
    public async Task StockDelta_IsAddedToTheLiveStock_WhenAnOrderComesInWhileItIsApplied()
    {
        var (product, warehouse) = await CreateProductAsync();
        var warehouses = _fixture.GetService<IWarehouseService>();
        var withSale = new Mock<IWarehouseService>();
        withSale.Setup(w => w.AdjustStock(It.IsAny<StockAdjustmentParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (StockAdjustmentParameters parameters, CancellationToken ct) =>
            {
                // After the handler read the product, and just before it changes the stock
                await SetStockAsync(product, 43);
                return await warehouses.AdjustStock(parameters, ct);
            });
        var engine = new McpProposalTestEngine(_fixture, [BulkHandler(withSale.Object)]);

        await ApplyAsync(engine, McpActionKind.BulkCatalogUpdate, new
        {
            productIds = new[] { product.Id },
            stockAdjustment = new { warehouseId = warehouse.Id, mode = "delta", quantity = 10 }
        });

        await ShouldHaveStockAsync(product, 53);
    }

    [Fact]
    public async Task StockDelta_IsStillApplied_WhenTheStockChangedAfterThePreview()
    {
        var (product, warehouse) = await CreateProductAsync();
        var engine = new McpProposalTestEngine(_fixture, [BulkHandler(_fixture.GetService<IWarehouseService>())]);
        var proposal = await StageAsync(engine, McpActionKind.BulkCatalogUpdate, new
        {
            productIds = new[] { product.Id },
            stockAdjustment = new { warehouseId = warehouse.Id, mode = "delta", quantity = 10 }
        });
        var change = proposal.Preview!.Changes.ShouldHaveSingleItem();
        change.NewValue.ShouldBe("10");
        change.Note!.ShouldContain("50");
        await SetStockAsync(product, 43);

        await ApplyAsync(engine, proposal);

        await ShouldHaveStockAsync(product, 53);
    }

    [Fact]
    public async Task NewStockFigure_IsRefused_WhenTheStockChangedAfterThePreview()
    {
        var (product, warehouse) = await CreateProductAsync();
        var engine = new McpProposalTestEngine(_fixture, [UpdateHandler()]);
        var proposal = await StageAsync(engine, McpActionKind.UpdateProduct, new
        {
            productRootId = product.ProductRootId,
            variantUpdates = new[] { new { variantId = product.Id, stockUpdates = new[] { new { warehouseId = warehouse.Id, stock = 12 } } } }
        });
        await SetStockAsync(product, 43);

        var result = await engine.Service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, engine.User, McpProposalTestEngine.BaseUrl);

        result.ErrorCode.ShouldBe("proposal_stale");
        result.ErrorMessage!.ShouldContain("Stock");
        await ShouldHaveStockAsync(product, 43);
    }

    private BulkCatalogUpdateProposalHandler BulkHandler(IWarehouseService warehouses) =>
        new(_fixture.GetService<IProductService>(), _fixture.GetService<ITaxService>(), warehouseService: warehouses);

    private UpdateProductProposalHandler UpdateHandler() => new(_fixture.GetService<IProductService>());

    private async Task<(Product Product, Warehouse Warehouse)> CreateProductAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var root = data.CreateProductRoot("Mug", data.CreateTaxGroup("VAT", 20m));
        var product = data.CreateProduct("Mug", root, price: 10m);
        data.AddWarehouseToProductRoot(root, warehouse);
        var stock = data.CreateProductWarehouse(product, warehouse, stock: 50);
        stock.ReorderPoint = 8;
        stock.ReorderQuantity = 25;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (product, warehouse);
    }

    private async Task SetStockAsync(Product product, int stock)
    {
        await using var db = _fixture.CreateDbContext();
        await db.ProductWarehouses.Where(pw => pw.ProductId == product.Id).ExecuteUpdateAsync(s => s.SetProperty(pw => pw.Stock, stock));
    }

    private async Task ShouldHaveStockAsync(Product product, int expected)
    {
        await using var db = _fixture.CreateDbContext();
        var saved = await db.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == product.Id);
        saved.Stock.ShouldBe(expected);
        saved.ReorderPoint.ShouldBe(8);
        saved.ReorderQuantity.ShouldBe(25);
        saved.TrackStock.ShouldBeTrue();
    }

    private static async Task<McpProposalDetailDto> StageAsync(McpProposalTestEngine engine, McpActionKind kind, object arguments)
    {
        var staged = await engine.Service.StageAsync(kind, engine.StageContext, JsonSerializer.SerializeToElement(arguments));
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
        return staged.ResultObject!;
    }

    private static async Task ApplyAsync(McpProposalTestEngine engine, McpActionKind kind, object arguments) =>
        await ApplyAsync(engine, await StageAsync(engine, kind, arguments));

    private static async Task ApplyAsync(McpProposalTestEngine engine, McpProposalDetailDto proposal)
    {
        var result = await engine.Service.ExecuteAsync(proposal.Id, proposal.ConfirmationPhrase, engine.User, McpProposalTestEngine.BaseUrl);
        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
    }
}
