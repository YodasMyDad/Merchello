using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Merchello.Controllers;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Saving a product changes only what the caller supplied: stock, exclusions, publishing state and variants that
/// changed after the page was opened stay as they are.
/// </summary>
[Collection("Integration Tests")]
public class ProductEditorSaveIsolationTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ServiceTestFixture _fixture;

    public ProductEditorSaveIsolationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
    }

    private IProductService ProductService => _fixture.GetService<IProductService>();

    [Fact]
    public async Task UpdateVariant_WithoutStockFields_LeavesEveryStockSettingAlone()
    {
        var (variant, warehouse) = await SeedAsync(stock: 10, reserved: 1, allowBackorder: true, backorderLimit: 7);
        await SetLiveStockAsync(variant.Id, 6);

        var result = await SaveVariantAsync(variant, $$"""
            { "name": "New name", "warehouseStock": [ { "warehouseId": "{{warehouse.Id}}" } ] }
            """);

        result.Success.ShouldBeTrue(Messages(result));
        var row = await RowAsync(variant.Id);
        row.Stock.ShouldBe(6);
        row.ReservedStock.ShouldBe(1);
        row.TrackStock.ShouldBeTrue();
        row.ReorderPoint.ShouldBe(2);
        row.ReorderQuantity.ShouldBe(25);
        row.AllowBackorder.ShouldBeTrue();
        row.BackorderLimit.ShouldBe(7);
        (await MovementCountAsync(variant.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task UpdateVariant_ReorderPointOnly_ChangesOnlyTheReorderPoint()
    {
        var (variant, warehouse) = await SeedAsync(stock: 10);
        await SetLiveStockAsync(variant.Id, 6);

        var result = await SaveVariantAsync(variant, $$"""
            { "warehouseStock": [ { "warehouseId": "{{warehouse.Id}}", "reorderPoint": 4 } ] }
            """);

        result.Success.ShouldBeTrue(Messages(result));
        var row = await RowAsync(variant.Id);
        row.ReorderPoint.ShouldBe(4);
        row.Stock.ShouldBe(6);
        row.ReorderQuantity.ShouldBe(25);
        (await MovementCountAsync(variant.Id)).ShouldBe(0, "no stock movement happened");
    }

    [Fact]
    public async Task UpdateVariant_StockOnly_DoesNotTurnTrackingOn()
    {
        var (variant, warehouse) = await SeedAsync(stock: 10, trackStock: false);

        var result = await SaveVariantAsync(variant, $$"""
            { "warehouseStock": [ { "warehouseId": "{{warehouse.Id}}", "stock": 12 } ] }
            """);

        result.Success.ShouldBeTrue(Messages(result));
        var row = await RowAsync(variant.Id);
        row.Stock.ShouldBe(12);
        row.TrackStock.ShouldBeFalse("tracking was not part of the request");
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task UpdateVariant_FullPayloadFromAnExistingApiCaller_StillReplacesEveryValue()
    {
        var (variant, warehouse) = await SeedAsync(stock: 10);

        var result = await SaveVariantAsync(variant, $$"""
            {
              "warehouseStock": [ {
                "warehouseId": "{{warehouse.Id}}", "stock": 3, "reorderPoint": null, "reorderQuantity": null,
                "trackStock": false, "allowBackorder": true, "backorderLimit": 5
              } ]
            }
            """);

        result.Success.ShouldBeTrue(Messages(result));
        var row = await RowAsync(variant.Id);
        row.Stock.ShouldBe(3);
        row.ReorderPoint.ShouldBeNull("an explicit null still clears the value");
        row.ReorderQuantity.ShouldBeNull();
        row.TrackStock.ShouldBeFalse();
        row.AllowBackorder.ShouldBeTrue();
        row.BackorderLimit.ShouldBe(5);
    }

    [Fact]
    public async Task UpdateVariant_StockEditedOnAStalePage_IsRefusedAndNamesTheLiveFigure()
    {
        var (variant, warehouse) = await SeedAsync(stock: 10);
        await SetLiveStockAsync(variant.Id, 6);

        var stale = await SaveVariantAsync(variant, StockEdit(warehouse.Id, stock: 20, expectedStock: 10, name: "Renamed"));

        stale.Success.ShouldBeFalse();
        Messages(stale).ShouldContain(warehouse.Name!);
        Messages(stale).ShouldContain("10");
        Messages(stale).ShouldContain("6");
        (await RowAsync(variant.Id)).Stock.ShouldBe(6);
        (await VariantAsync(variant.Id)).Name.ShouldNotBe("Renamed", "nothing is saved when the stock figure is out of date");

        // The merchant has now seen the live figure and confirms their number
        var confirmed = await SaveVariantAsync(variant, StockEdit(warehouse.Id, stock: 20, expectedStock: 6));

        confirmed.Success.ShouldBeTrue(Messages(confirmed));
        (await RowAsync(variant.Id)).Stock.ShouldBe(20);
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task UpdateVariant_StockEdit_KeepsReservationsMadeSinceThePageOpened()
    {
        var (variant, warehouse) = await SeedAsync(stock: 10);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.ProductWarehouses.SingleAsync(x => x.ProductId == variant.Id)).ReservedStock = 3;
            await db.SaveChangesAsync();
        }

        var result = await SaveVariantAsync(variant, StockEdit(warehouse.Id, stock: 20, expectedStock: 10));

        result.Success.ShouldBeTrue(Messages(result));
        var row = await RowAsync(variant.Id);
        row.Stock.ShouldBe(20);
        row.ReservedStock.ShouldBe(3);
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task UpdateVariant_RetryOfAStockEditThatAlreadyCommitted_Succeeds()
    {
        var (variant, warehouse) = await SeedAsync(stock: 10);
        var edit = StockEdit(warehouse.Id, stock: 20, expectedStock: 10);

        (await SaveVariantAsync(variant, edit)).Success.ShouldBeTrue();
        var retry = await SaveVariantAsync(variant, edit);

        retry.Success.ShouldBeTrue(Messages(retry));
        (await RowAsync(variant.Id)).Stock.ShouldBe(20);
        (await MovementCountAsync(variant.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task WarehouseWithoutAStockRecord_IsShownAsOutOfStock_AndAFirstStockFigureIsTracked()
    {
        var (variant, _) = await SeedAsync(stock: 0);
        var builder = _fixture.CreateDataBuilder();
        var second = builder.CreateWarehouse("Second", "GB");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var assigned = await ProductService.UpdateProductRoot(variant.ProductRootId, new UpdateProductRootDto
        {
            WarehouseIds = [.. (await WarehouseIdsAsync(variant.ProductRootId)), second.Id]
        });
        assigned.Success.ShouldBeTrue(Messages(assigned));

        var detail = await ProductService.GetProductRootWithDetails(variant.ProductRootId);
        var shown = detail!.Variants.Single().WarehouseStock.Single(w => w.WarehouseId == second.Id);
        shown.TrackStock.ShouldBeTrue("the storefront cannot sell from a warehouse with no stock record");
        shown.AvailableStock.ShouldBe(0);

        var stocked = await SaveVariantAsync(variant, StockEdit(second.Id, stock: 5, expectedStock: 0));
        stocked.Success.ShouldBeTrue(Messages(stocked));
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.AsNoTracking()
            .SingleAsync(w => w.ProductId == variant.Id && w.WarehouseId == second.Id);
        row.Stock.ShouldBe(5);
        row.TrackStock.ShouldBeTrue();
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Theory]
    [InlineData(false, 0, StockStatus.Untracked, true)]
    [InlineData(true, 40, StockStatus.InStock, true)]
    [InlineData(true, 0, StockStatus.OutOfStock, false)]
    public async Task SecondWarehouseWithoutAStockRecord_DoesNotHideWhatTheFirstOneCanSell(
        bool trackStock, int stock, StockStatus expectedStatus, bool canBeDefault)
    {
        var (variant, warehouse) = await SeedAsync(stock: stock, trackStock: trackStock);
        var second = await AddWarehouseAsync("Second");
        await SetRootWarehousesAsync(variant.ProductRootId, warehouse.Id, second.Id);

        var shown = await ShownAsync(variant.ProductRootId);

        shown.StockStatus.ShouldBe(expectedStatus);
        shown.CanBeDefault.ShouldBe(canBeDefault);
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task BulkAssignWarehouse_VariantInStockElsewhere_IsStillShownInStock()
    {
        var (variant, _) = await SeedAsync(stock: 40);
        var second = await AddWarehouseAsync("Second");

        await BulkAssignAsync(variant.ProductRootId, second.Id);

        (await ShownAsync(variant.ProductRootId)).StockStatus.ShouldBe(StockStatus.InStock);
    }

    [Fact]
    public async Task UpdateVariant_StaleStockAtTwoWarehouses_ReportsBothAndSavesNeither()
    {
        var (variant, first) = await SeedAsync(stock: 6);
        var second = await AddWarehouseAsync("Second");
        await BulkAssignAsync(variant.ProductRootId, second.Id);

        var result = await SaveVariantAsync(variant, $$"""
            {
              "warehouseStock": [
                { "warehouseId": "{{first.Id}}", "stock": 20, "expectedStock": 10 },
                { "warehouseId": "{{second.Id}}", "stock": 30, "expectedStock": 3 }
              ]
            }
            """);

        result.Success.ShouldBeFalse();
        Messages(result).ShouldContain("Stock at Main Warehouse changed from 10 to 6 while");
        Messages(result).ShouldContain("Stock at Second changed from 3 to 0 while");
        (await RowAtAsync(variant.Id, first.Id)).Stock.ShouldBe(6);
        (await RowAtAsync(variant.Id, second.Id)).Stock.ShouldBe(0);
    }

    [Fact]
    public async Task UpdateVariantEndpoint_StaleStock_NamesTheRefusedFiguresById()
    {
        // Two warehouses with the same name can only be told apart by ID, and a name can contain "not found"
        var (variant, first) = await SeedAsync(stock: 6);
        var second = await AddWarehouseAsync("Not found depot");
        await BulkAssignAsync(variant.ProductRootId, second.Id);
        var controller = CreateController();

        var response = await controller.UpdateVariant(
            variant.ProductRootId,
            variant.Id,
            JsonSerializer.Deserialize<UpdateVariantDto>($$"""
                {
                  "warehouseStock": [
                    { "warehouseId": "{{first.Id}}", "stock": 20, "expectedStock": 10 },
                    { "warehouseId": "{{second.Id}}", "stock": 30, "expectedStock": 3 }
                  ]
                }
                """, WireOptions)!,
            CancellationToken.None);

        var body = JsonSerializer.SerializeToElement(response.ShouldBeOfType<BadRequestObjectResult>().Value, WireOptions);
        body.GetProperty("errors").GetArrayLength().ShouldBe(2, "older clients still read the messages");
        body.GetProperty("stockConflicts").GetRawText().ShouldBe(JsonSerializer.Serialize(
            new[]
            {
                new { variantId = variant.Id, warehouseId = first.Id, expectedStock = 10, liveStock = 6 },
                new { variantId = variant.Id, warehouseId = second.Id, expectedStock = 3, liveStock = 0 }
            }));
    }

    [Fact]
    public async Task ChangeShippingExclusions_AppliesTheNamedOptionsToEveryVariant_AndKeepsTheOthers()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "GB");
        var letterbox = builder.CreateShippingOption("Letterbox", warehouse);
        var express = builder.CreateShippingOption("Express", warehouse);
        var root = builder.CreateProductRoot("Shirt");
        var small = builder.CreateProduct("S", root, 10m);
        var large = builder.CreateProduct("XXL", root, 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await ProductService.ChangeShippingExclusionsAsync(new ChangeShippingExclusionsParameters
        {
            ProductRootId = root.Id,
            VariantId = large.Id,
            ExcludeShippingOptionIds = [letterbox.Id]
        })).Success.ShouldBeTrue();
        (await ProductService.ChangeShippingExclusionsAsync(new ChangeShippingExclusionsParameters
        {
            ProductRootId = root.Id,
            ExcludeShippingOptionIds = [express.Id]
        })).Success.ShouldBeTrue();

        (await ExclusionsAsync(small.Id)).ShouldBe([express.Id]);
        (await ExclusionsAsync(large.Id)).ShouldBe([letterbox.Id, express.Id], ignoreOrder: true);

        (await ProductService.ChangeShippingExclusionsAsync(new ChangeShippingExclusionsParameters
        {
            ProductRootId = root.Id,
            AllowShippingOptionIds = [express.Id]
        })).Success.ShouldBeTrue();

        (await ExclusionsAsync(small.Id)).ShouldBeEmpty();
        (await VariantAsync(small.Id)).ShippingRestrictionMode.ShouldBe(ShippingRestrictionMode.None);
        (await ExclusionsAsync(large.Id)).ShouldBe([letterbox.Id]);
        (await VariantAsync(large.Id)).ShippingRestrictionMode.ShouldBe(ShippingRestrictionMode.ExcludeList);
    }

    [Fact]
    public async Task ChangeShippingExclusions_VariantOfAnotherProduct_IsNotFound()
    {
        var (variant, _) = await SeedAsync(stock: 1);

        var result = await ProductService.ChangeShippingExclusionsAsync(new ChangeShippingExclusionsParameters
        {
            ProductRootId = Guid.NewGuid(),
            VariantId = variant.Id
        });

        result.Success.ShouldBeFalse();
        Messages(result).ShouldContain("not found");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)] // Control: passes on the old code too
    public async Task SimpleModeDefaultWarehouse_KeepsTheVariantsTracking(bool trackedElsewhere, bool expectedTracking)
    {
        var (variant, _) = await SeedAsync(stock: 0, trackStock: trackedElsewhere);
        var defaultWarehouse = await AddWarehouseAsync("Default");
        await SetRootWarehousesAsync(variant.ProductRootId);
        await using (var db = _fixture.CreateDbContext())
        {
            // The fixture runs in Simple Mode without a chosen default, so the oldest warehouse is the default
            (await db.Warehouses.SingleAsync(w => w.Id == defaultWarehouse.Id)).DateCreated = DateTime.UtcNow.AddYears(-1);
            await db.SaveChangesAsync();
        }

        (await ProductService.UpdateProductRoot(variant.ProductRootId, new UpdateProductRootDto { IsDigitalProduct = false }))
            .Success.ShouldBeTrue();

        (await RowAtAsync(variant.Id, defaultWarehouse.Id)).TrackStock.ShouldBe(expectedTracking);
    }

    [Fact]
    public async Task BulkAssignWarehouse_SoldOutTrackedVariant_StaysSoldOut()
    {
        var (variant, _) = await SeedAsync(stock: 0, allowBackorder: true, backorderLimit: 0);
        var second = await AddWarehouseAsync("Second");

        await BulkAssignAsync(variant.ProductRootId, second.Id);

        var row = await RowAtAsync(variant.Id, second.Id);
        row.TrackStock.ShouldBeTrue();
        row.Stock.ShouldBe(0);
        row.AllowBackorder.ShouldBeFalse("a new location must not add backorder capacity");
        (await CanSupplyAsync(variant.Id, 1)).ShouldBeFalse();
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task BulkAssignWarehouse_DeliberatelyUntrackedVariant_StaysUntracked()
    {
        var (variant, _) = await SeedAsync(stock: 0, trackStock: false);
        var second = await AddWarehouseAsync("Second");

        await BulkAssignAsync(variant.ProductRootId, second.Id);

        (await RowAtAsync(variant.Id, second.Id)).TrackStock.ShouldBeFalse();
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task BulkEdit_MovingAnUntrackedVariantToAnotherWarehouse_StaysUntracked()
    {
        var (variant, first) = await SeedAsync(stock: 0, trackStock: false);
        var second = await AddWarehouseAsync("Second");

        await BulkAssignAsync(variant.ProductRootId, second.Id, removeWarehouseId: first.Id);

        (await RowAsync(variant.Id)).WarehouseId.ShouldBe(second.Id);
        (await RowAsync(variant.Id)).TrackStock.ShouldBeFalse();
    }

    [Fact]
    public async Task BulkAssignWarehouse_VariantWithNoStockRecord_StartsTrackedAndEmpty()
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Unassigned");
        var variant = builder.CreateProduct("Unassigned", root, 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var warehouse = await AddWarehouseAsync("First");

        await BulkAssignAsync(root.Id, warehouse.Id);

        var row = await RowAtAsync(variant.Id, warehouse.Id);
        row.TrackStock.ShouldBeTrue();
        row.Stock.ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProductPutBackToDraft_AfterItsPublishDate_StaysInDraft(bool resendsPublishDate)
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var publishAt = DateTime.UtcNow.AddDays(-1);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Draft, publishAt);
        using var job = CreateJob();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active, "the schedule publishes it");

        var request = new UpdateProductRootDto
        {
            Status = ProductStatus.Draft,
            PublishAtUtc = resendsPublishDate ? publishAt : null
        };
        (await ProductService.UpdateProductRoot(variant.ProductRootId, request)).Success.ShouldBeTrue();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Draft);

        // A second identical full payload must not bring the spent date back
        (await ProductService.UpdateProductRoot(variant.ProductRootId, request)).Success.ShouldBeTrue();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Draft);
    }

    [Theory]
    [InlineData("yyyy-MM-ddTHH:mm:ss.fffZ", 0)]
    [InlineData("yyyy-MM-ddTHH:mm:ss", 0)]
    [InlineData("yyyy-MM-ddTHH:mm:ss.fff+05:30", 330)]
    [InlineData("yyyy-MM-ddTHH:mm:ss-08:00", -480)]
    public async Task CancelledPublishDate_SentAgainInAnotherFormat_StaysCancelled(string format, int offsetMinutes)
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var publishAt = DateTime.UtcNow.AddDays(-3).AddTicks(1234567);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Active, publishAt);
        var sent = publishAt.AddMinutes(offsetMinutes).ToString(format.Replace("Z", "'Z'"), CultureInfo.InvariantCulture);
        var request = JsonSerializer.Deserialize<UpdateProductRootDto>(
            $$"""{ "status": "Draft", "publishAtUtc": "{{sent}}" }""", WireOptions)!;
        using var job = CreateJob();

        for (var save = 1; save <= 3; save++)
        {
            (await ProductService.UpdateProductRoot(variant.ProductRootId, request)).Success.ShouldBeTrue();
            await job.ProcessScheduledTransitionsAsync();
            (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Draft, $"save {save}");
        }
    }

    [Fact]
    public async Task DifferentPastDate_OnADraftWithACancelledDate_Publishes_AndTheOldDateIsForgotten()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var cancelled = DateTime.UtcNow.AddDays(-3);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Active, cancelled);
        await SaveScheduleAsync(ProductStatus.Draft, publishAt: cancelled);
        CancelledPublishAt(await RootAsync(variant.ProductRootId)).ShouldNotBeNull();

        await SaveScheduleAsync(ProductStatus.Draft, publishAt: cancelled.AddHours(1));
        CancelledPublishAt(await RootAsync(variant.ProductRootId)).ShouldBeNull();
        using var job = CreateJob();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active);

        async Task SaveScheduleAsync(ProductStatus status, DateTime publishAt) =>
            (await ProductService.UpdateProductRoot(
                variant.ProductRootId,
                new UpdateProductRootDto { Status = status, PublishAtUtc = publishAt })).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task CancelledPublishDate_SentAgainAfterAPersonPublished_StaysCancelled()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var publishAt = DateTime.UtcNow.AddDays(-3);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Active, publishAt);
        var draftWithOldDate = new UpdateProductRootDto { Status = ProductStatus.Draft, PublishAtUtc = publishAt };
        using var job = CreateJob();

        foreach (var publishByHand in new UpdateProductRootDto[]
        {
            new() { Status = ProductStatus.Active },
            new() { Status = ProductStatus.Active, PublishAtUtc = publishAt }
        })
        {
            await SaveRootAsync(variant.ProductRootId, draftWithOldDate);
            await SaveRootAsync(variant.ProductRootId, publishByHand);
            await SaveRootAsync(variant.ProductRootId, draftWithOldDate);
            await job.ProcessScheduledTransitionsAsync();
            (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Draft);
        }
    }

    [Fact]
    public async Task CancelledUnpublishDate_SentAgainAfterAPersonArchived_StaysCancelled()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var unpublishAt = DateTime.UtcNow.AddDays(-3);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Archived, null, unpublishAt);
        var activeWithOldDate = new UpdateProductRootDto { Status = ProductStatus.Active, UnpublishAtUtc = unpublishAt };
        using var job = CreateJob();

        await SaveRootAsync(variant.ProductRootId, activeWithOldDate);
        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { Status = ProductStatus.Archived });
        await SaveRootAsync(variant.ProductRootId, activeWithOldDate);
        await job.ProcessScheduledTransitionsAsync();

        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active);
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Theory]
    [InlineData(ProductStatus.Active)]
    [InlineData(ProductStatus.Draft)]
    public async Task NewPublishSchedule_AfterACancelledDate_StillRuns(ProductStatus statusWhenScheduled)
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var cancelled = DateTime.UtcNow.AddDays(-3);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Active, cancelled);
        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { Status = ProductStatus.Draft, PublishAtUtc = cancelled });
        using var job = CreateJob();

        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { Status = statusWhenScheduled });
        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { PublishAtUtc = DateTime.UtcNow.AddDays(1) });
        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { Status = ProductStatus.Draft });
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Draft, "the new date is not due yet");

        // The new date passes
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Draft, DateTime.UtcNow.AddMinutes(-1));
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active);
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Theory]
    [InlineData(ProductStatus.Active)]
    [InlineData(ProductStatus.Archived)]
    public async Task NewUnpublishSchedule_AfterACancelledDate_StillRuns(ProductStatus statusWhenScheduled)
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var cancelled = DateTime.UtcNow.AddDays(-3);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Archived, null, cancelled);
        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { Status = ProductStatus.Active, UnpublishAtUtc = cancelled });
        using var job = CreateJob();

        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { Status = statusWhenScheduled });
        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { UnpublishAtUtc = DateTime.UtcNow.AddDays(1) });
        await SaveRootAsync(variant.ProductRootId, new UpdateProductRootDto { Status = ProductStatus.Active });
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active, "the new date is not due yet");

        // The new date passes
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Active, null, DateTime.UtcNow.AddMinutes(-1));
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Archived);
    }

    [Fact]
    public async Task SameFullPayloadSentTwice_KeepsAProductMadeActiveAgainOutOfTheArchive()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var unpublishAt = DateTime.UtcNow.AddDays(-3);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Archived, null, unpublishAt);
        var request = new UpdateProductRootDto { Status = ProductStatus.Active, UnpublishAtUtc = unpublishAt };
        using var job = CreateJob();

        for (var save = 1; save <= 2; save++)
        {
            (await ProductService.UpdateProductRoot(variant.ProductRootId, request)).Success.ShouldBeTrue();
            await job.ProcessScheduledTransitionsAsync();
            (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active, $"save {save}");
        }
    }

    [Fact]
    public async Task CancelledPublishDate_IsStored_ButNotVisibleInExtendedDataOrACopy()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Active, DateTime.UtcNow.AddDays(-3));
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.RootProducts.SingleAsync(r => r.Id == variant.ProductRootId)).ExtendedData["Fabric"] = "Wool";
            await db.SaveChangesAsync();
        }

        (await ProductService.UpdateProductRoot(
            variant.ProductRootId, new UpdateProductRootDto { Status = ProductStatus.Draft })).Success.ShouldBeTrue();

        var root = await RootAsync(variant.ProductRootId);
        CancelledPublishAt(root).ShouldNotBeNull();
        root.ExtendedData.Keys.ShouldBe(["Fabric"]);
        JsonSerializer.Serialize(root.ExtendedData).ShouldBe("{\"Fabric\":\"Wool\"}", "exports write this JSON");

        var copy = await _fixture.GetService<IProductCatalogOpsService>().CloneProductAsync(
            new CloneProductParameters { SourceProductRootId = variant.ProductRootId, NewRootName = "Copy" });
        copy.Success.ShouldBeTrue(Messages(copy));
        await using var check = _fixture.CreateDbContext();
        var copied = await check.RootProducts.AsNoTracking().SingleAsync(r => r.RootName == "Copy");
        copied.ExtendedData.Keys.ShouldBe(["Fabric"]);
        CancelledPublishAt(copied).ShouldBeNull();
    }

    [Fact]
    public async Task BulkEditToDraft_AfterThePublishDate_StaysInDraft()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Active, DateTime.UtcNow.AddDays(-1));

        var result = await _fixture.GetService<IProductCatalogOpsService>().BulkEditProductsAsync(
            new BulkEditProductsParameters
            {
                Request = new BulkEditProductsDto { ProductRootIds = [variant.ProductRootId], Status = ProductStatus.Draft }
            });
        result.Success.ShouldBeTrue(Messages(result));
        result.ResultObject!.RemovedScheduleDateCount.ShouldBe(1, "the user is told that the old date is gone");

        using var job = CreateJob();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Draft);
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task ProductPutBackToDraft_WithAFuturePublishDate_KeepsItsSchedule()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Active, DateTime.UtcNow.AddDays(-1));
        var future = DateTime.UtcNow.AddDays(2);

        (await ProductService.UpdateProductRoot(variant.ProductRootId, new UpdateProductRootDto
        {
            Status = ProductStatus.Draft,
            PublishAtUtc = future
        })).Success.ShouldBeTrue();

        var root = await RootAsync(variant.ProductRootId);
        root.Status.ShouldBe(ProductStatus.Draft);
        root.PublishAtUtc!.Value.ShouldBe(future, TimeSpan.FromSeconds(1));
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task ScheduledDraft_SavedAfterItsDateButBeforeTheJobRuns_StillPublishes()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        var publishAt = DateTime.UtcNow.AddMinutes(-30); // for example the site was down for the upgrade
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Draft, publishAt);

        (await ProductService.UpdateProductRoot(variant.ProductRootId, new UpdateProductRootDto
        {
            RootName = "Renamed",
            Status = ProductStatus.Draft,
            PublishAtUtc = publishAt
        })).Success.ShouldBeTrue();

        using var job = CreateJob();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active);
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(60 * 24)]
    public async Task Draft_GivenAPastPublishDateInThisSave_Publishes(int minutesAgo)
    {
        var (variant, _) = await SeedAsync(stock: 1);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Draft, null);

        // "Now" is picked in whole minutes and can be saved much later
        (await ProductService.UpdateProductRoot(variant.ProductRootId, new UpdateProductRootDto
        {
            PublishAtUtc = DateTime.UtcNow.AddMinutes(-minutesAgo)
        })).Success.ShouldBeTrue();

        using var job = CreateJob();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Draft_WithBothDatesPast_EditingOnlyTheEndDate_StaysInDraft(bool clearsEndDate)
    {
        var (variant, _) = await SeedAsync(stock: 1);
        await SetPublishingAsync(
            variant.ProductRootId, ProductStatus.Draft, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(-2));

        (await ProductService.UpdateProductRoot(variant.ProductRootId, new UpdateProductRootDto
        {
            ClearUnpublishAtUtc = clearsEndDate,
            UnpublishAtUtc = clearsEndDate ? null : DateTime.UtcNow.AddDays(30)
        })).Success.ShouldBeTrue();

        using var job = CreateJob();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Draft);
    }

    [Fact]
    public async Task ProductMadeActiveAgain_AfterItsUnpublishDate_IsNotArchivedByTheJob()
    {
        var (variant, _) = await SeedAsync(stock: 1);
        await SetPublishingAsync(variant.ProductRootId, ProductStatus.Archived, null, DateTime.UtcNow.AddDays(-1));

        (await ProductService.UpdateProductRoot(variant.ProductRootId, new UpdateProductRootDto
        {
            Status = ProductStatus.Active
        })).Success.ShouldBeTrue();

        using var job = CreateJob();
        await job.ProcessScheduledTransitionsAsync();
        (await RootAsync(variant.ProductRootId)).Status.ShouldBe(ProductStatus.Active);
    }

    [Fact]
    public async Task AddingAnOptionValue_AfterReorderingOptions_CreatesOnlyTheNewCombinations()
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Shirt");
        builder.CreateProduct("Shirt", root, 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var created = await ProductService.SaveProductOptions(root.Id,
        [
            Option(null, "Size", 0, (null, "S"), (null, "M")),
            Option(null, "Colour", 1, (null, "Red"), (null, "Blue"))
        ]);
        created.Success.ShouldBeTrue(Messages(created));
        var size = created.ResultObject!.Single(o => o.Name == "Size");
        var colour = created.ResultObject!.Single(o => o.Name == "Colour");
        var originalIds = (await VariantsAsync(root.Id)).Select(v => v.Id).ToList();
        originalIds.Count.ShouldBe(4);

        List<SaveProductOptionDto> Reordered(params (Guid?, string)[] extraSizes) =>
        [
            Option(colour.Id, "Colour", 0, [.. colour.ProductOptionValues.Select(v => ((Guid?)v.Id, v.Name!))]),
            Option(size.Id, "Size", 1, [.. size.ProductOptionValues.Select(v => ((Guid?)v.Id, v.Name!)), .. extraSizes])
        ];

        (await ProductService.SaveProductOptions(root.Id, Reordered())).Success.ShouldBeTrue();
        var added = await ProductService.SaveProductOptions(root.Id, Reordered((null, "L")));
        added.Success.ShouldBeTrue(Messages(added));

        var variants = await VariantsAsync(root.Id);
        variants.Count.ShouldBe(6);
        originalIds.ShouldBeSubsetOf(variants.Select(v => v.Id));
        variants
            .Select(v => string.Join(",", v.VariantOptionsKey!.Split(',').Order(StringComparer.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count()
            .ShouldBe(6, "no two variants share a combination");
    }

    [Fact]
    public async Task ShippingExclusions_LockTheVariantRowsBeforeReadingThem()
    {
        var (variant, _, express) = await SeedShippingOptionsAsync();
        var commands = new ProductCommandRecorder();
        var service = CreateProductService(_fixture.CreateScopeProvider(commands));

        foreach (var save in new Func<Task<CrudResult<bool>>>[]
        {
            () => service.ChangeShippingExclusionsAsync(new ChangeShippingExclusionsParameters
            {
                ProductRootId = variant.ProductRootId, ExcludeShippingOptionIds = [express]
            }),
            () => service.UpdateProductRootExcludedShippingOptionsAsync(variant.ProductRootId, []),
            () => service.UpdateVariantExcludedShippingOptions(variant.Id, [express])
        })
        {
            commands.Texts.Clear();
            (await save()).Success.ShouldBeTrue();
            commands.Texts.First(t => t.Contains("ShippingRestrictionMode")).ShouldMatch(ProductCommandRecorder.ProductUpdate);
        }
    }

    [Fact]
    public async Task ShippingExclusions_LockTheVariantRowsInTheOrderThatSaveChangesUpdatesThem()
    {
        var (variant, _, express) = await SeedShippingOptionsAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var root = await db.RootProducts.SingleAsync(r => r.Id == variant.ProductRootId);
            var builder = new TestDataBuilder(db, _fixture.GetService<ICurrencyService>());
            for (var i = 0; i < 8; i++) builder.CreateProduct($"Variant {i}", root);
            await builder.SaveChangesAsync();
        }

        var commands = new ProductCommandRecorder();
        var scopeProvider = _fixture.CreateScopeProvider(commands);

        (await CreateProductService(scopeProvider)
            .UpdateProductRootExcludedShippingOptionsAsync(variant.ProductRootId, [express])).Success.ShouldBeTrue();
        var locked = commands.UpdatedIds.Take(9).ToList();

        commands.UpdatedIds.Clear();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                foreach (var product in await db.Products.Where(p => p.ProductRootId == variant.ProductRootId).ToListAsync())
                {
                    product.Price += 1;
                }

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        locked.Distinct().Count().ShouldBe(9);
        locked.ShouldBe(commands.UpdatedIds);
    }

    [Fact]
    public async Task ShippingExclusions_ReadAllVariantsInOneQuery()
    {
        var (variant, _, express) = await SeedShippingOptionsAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var root = await db.RootProducts.SingleAsync(r => r.Id == variant.ProductRootId);
            var builder = new TestDataBuilder(db, _fixture.GetService<ICurrencyService>());
            for (var i = 0; i < 8; i++) builder.CreateProduct($"Variant {i}", root);
            await builder.SaveChangesAsync();
        }

        var commands = new ProductCommandRecorder();
        (await CreateProductService(_fixture.CreateScopeProvider(commands))
            .UpdateProductRootExcludedShippingOptionsAsync(variant.ProductRootId, [express])).Success.ShouldBeTrue();

        commands.Texts.Count(t => t.StartsWith("SELECT") && t.Contains("ExcludedShippingOptions")).ShouldBe(1);
        await using var check = _fixture.CreateDbContext();
        (await check.Products.CountAsync(p => p.ExcludedShippingOptions.Any(so => so.Id == express))).ShouldBe(9);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(int.MaxValue, false)]
    public async Task ShippingExclusions_ChosenAsDeadlockVictim_AreReadAndSavedAgain(int deadlocks, bool isSaved)
    {
        var (variant, _, express) = await SeedShippingOptionsAsync();
        var interceptor = new ExclusionDeadlockInterceptor(deadlocks);
        var service = CreateProductService(_fixture.CreateScopeProvider(interceptor));

        Task<CrudResult<bool>> SaveAsync() => service.UpdateProductRootExcludedShippingOptionsAsync(variant.ProductRootId, [express]);
        if (isSaved)
        {
            var result = await SaveAsync();
            result.Success.ShouldBeTrue();
            result.Messages.ShouldBeEmpty();
        }
        else
        {
            // EF Core wraps a deadlock in an InvalidOperationException on SQL Server, to suggest a retry
            var error = await Should.ThrowAsync<Exception>(SaveAsync);
            (error is InvalidOperationException ? error.InnerException : error).ShouldBeOfType<DbUpdateException>()
                .InnerException.ShouldBeOfType<SqlException>().Number.ShouldBe(1205);
        }

        interceptor.Attempts.ShouldBe(isSaved ? 2 : 5);
        await using var db = _fixture.CreateDbContext();
        var saved = await db.Products.Include(p => p.ExcludedShippingOptions).SingleAsync(p => p.Id == variant.Id);
        saved.ExcludedShippingOptions.Select(so => so.Id).ShouldBe(isSaved ? [express] : []);
        saved.ShippingRestrictionMode.ShouldBe(isSaved ? ShippingRestrictionMode.ExcludeList : ShippingRestrictionMode.None);
    }

    // Control: passes on the old code too. Guards behaviour that the fix must keep.
    [Fact]
    public async Task ShippingExclusions_LeftWithTheWrongMode_AreRepairedByTheNextSave()
    {
        var (variant, _, express) = await SeedShippingOptionsAsync();
        (await ProductService.UpdateVariantExcludedShippingOptions(variant.Id, [express])).Success.ShouldBeTrue();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Products.SingleAsync(p => p.Id == variant.Id)).ShippingRestrictionMode = ShippingRestrictionMode.None;
            await db.SaveChangesAsync();
        }

        (await ProductService.UpdateVariantExcludedShippingOptions(variant.Id, [express])).Success.ShouldBeTrue();

        (await VariantAsync(variant.Id)).ShippingRestrictionMode.ShouldBe(ShippingRestrictionMode.ExcludeList);
        (await ExclusionsAsync(variant.Id)).ShouldBe([express]);
    }

    [Fact]
    public async Task ShippingExclusions_ThatChange_ClearCachedQuotesAndAnnounceTheProduct()
    {
        var (variant, _, express) = await SeedShippingOptionsAsync();
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        var service = CreateProductService(publisher.Object);

        (await service.UpdateVariantExcludedShippingOptions(variant.Id, [express])).Success.ShouldBeTrue();
        (await service.UpdateProductRootExcludedShippingOptionsAsync(variant.ProductRootId, [])).Success.ShouldBeTrue();
        (await service.ChangeShippingExclusionsAsync(new ChangeShippingExclusionsParameters
        {
            ProductRootId = variant.ProductRootId, ExcludeShippingOptionIds = [express]
        })).Success.ShouldBeTrue();
        // The same request again changes nothing, so it announces nothing
        (await service.UpdateProductRootExcludedShippingOptionsAsync(variant.ProductRootId, [express])).Success.ShouldBeTrue();

        publisher.Verify(
            p => p.PublishAsync(
                It.Is<ProductSavedNotification>(n => n.Product.Id == variant.ProductRootId), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
        _fixture.CacheServiceMock.Verify(
            c => c.RemoveByTagAsync(Merchello.Core.Constants.CacheTags.ShippingQuotes, It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Theory]
    [InlineData("PATCH", """{ "excludeShippingOptionIds": null }""")]
    [InlineData("PATCH", """{ "allowShippingOptionIds": null }""")]
    [InlineData("PUT product", """{ "excludedShippingOptionIds": null }""")]
    [InlineData("PUT variant", """{ "excludedShippingOptionIds": null }""")]
    public async Task ShippingExclusionEndpoints_NullIdList_IsABadRequest(string endpoint, string json)
    {
        var (variant, _, express) = await SeedShippingOptionsAsync();
        (await ProductService.UpdateVariantExcludedShippingOptions(variant.Id, [express])).Success.ShouldBeTrue();
        var controller = CreateController();
        var rootId = variant.ProductRootId;

        var response = endpoint switch
        {
            "PATCH" => await controller.ChangeShippingExclusions(rootId, Read<ChangeShippingExclusionsDto>(), CancellationToken.None),
            "PUT product" => await controller.UpdateProductShippingExclusions(rootId, Read<UpdateShippingExclusionsDto>(), CancellationToken.None),
            _ => await controller.UpdateVariantShippingExclusions(rootId, variant.Id, Read<UpdateShippingExclusionsDto>(), CancellationToken.None)
        };

        response.ShouldBeOfType<BadRequestObjectResult>();
        (await ExclusionsAsync(variant.Id)).ShouldBe([express]);

        T Read<T>() => JsonSerializer.Deserialize<T>(json, WireOptions)!;
    }

    private IProductService CreateProductService(params object[] replacements) =>
        ActivatorUtilities.CreateInstance<ProductService>(_fixture.GetService<IServiceProvider>(), replacements);

    private ProductsApiController CreateController() => ActivatorUtilities.CreateInstance<ProductsApiController>(
        _fixture.GetService<IServiceProvider>(),
        Mock.Of<IGoogleShoppingCategoryService>(),
        Mock.Of<IContentTypeService>(),
        Mock.Of<IDataTypeService>());

    private static DateTime? CancelledPublishAt(ProductRoot root) =>
        ((ProductRootExtendedData)root.ExtendedData).CancelledPublishAtUtc;

    private async Task<(Product Variant, Guid Letterbox, Guid Express)> SeedShippingOptionsAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "GB");
        var letterbox = builder.CreateShippingOption("Letterbox", warehouse);
        var express = builder.CreateShippingOption("Express", warehouse);
        var root = builder.CreateProductRoot("Shirt");
        var variant = builder.CreateProduct("S", root, 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (variant, letterbox.Id, express.Id);
    }

    private static string WithDoubleQuotes(DbCommand command) => command.CommandText.Replace('[', '"').Replace(']', '"');

    /// <summary>Records the commands that touch the products table, with the identifiers in double quotes on both databases.</summary>
    private sealed class ProductCommandRecorder : DbCommandInterceptor
    {
        // SQL Server writes ExecuteUpdate as UPDATE "m" SET ... FROM "merchelloProducts" AS "m"
        public const string ProductUpdate =
            """^(SET NOCOUNT (ON|OFF);\s+)?UPDATE ("merchelloProducts"|(?<alias>"\w+")\s+SET [^;]+\sFROM "merchelloProducts" AS \k<alias>)""";

        public List<string> Texts { get; } = [];

        public List<Guid> UpdatedIds { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            var text = WithDoubleQuotes(command);
            if (text.Contains("\"merchelloProducts\"")) Texts.Add(text);
            if (Regex.IsMatch(text, ProductUpdate))
            {
                UpdatedIds.AddRange(command.Parameters.Cast<DbParameter>()
                    .Where(p => Guid.TryParse(p.Value?.ToString(), out _))
                    .Select(p => Guid.Parse(p.Value!.ToString()!)));
            }
        }
    }

    /// <summary>
    /// Fails the first inserts of an exclusion with the error SQL Server gives to a deadlock victim.
    /// </summary>
    private sealed class ExclusionDeadlockInterceptor(int deadlocks) : DbCommandInterceptor
    {
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            FailWhenDue(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            FailWhenDue(command);
            return ValueTask.FromResult(result);
        }

        private void FailWhenDue(DbCommand command)
        {
            if (!WithDoubleQuotes(command).Contains("INSERT INTO \"merchelloProductExcludedShippingOptions\"")) return;
            if (++Attempts <= deadlocks) throw SqlServerDeadlock.CreateException();
        }
    }

    private static SaveProductOptionDto Option(Guid? id, string name, int sortOrder, params (Guid? Id, string Name)[] values) => new()
    {
        Id = id,
        Name = name,
        SortOrder = sortOrder,
        IsVariant = true,
        Values = [.. values.Select((v, i) => new SaveOptionValueDto { Id = v.Id, Name = v.Name, SortOrder = i })]
    };

    private static string StockEdit(Guid warehouseId, int stock, int expectedStock, string? name = null) => $$"""
        {
          {{(name == null ? "" : $"\"name\": \"{name}\",")}}
          "warehouseStock": [ { "warehouseId": "{{warehouseId}}", "stock": {{stock}}, "expectedStock": {{expectedStock}} } ]
        }
        """;

    private Task<CrudResult<Product>> SaveVariantAsync(Product variant, string json) =>
        ProductService.UpdateVariant(
            variant.ProductRootId,
            variant.Id,
            JsonSerializer.Deserialize<UpdateVariantDto>(json, WireOptions)!);

    private static string Messages<T>(CrudResult<T> result) => string.Join("; ", result.Messages.Select(m => m.Message));

    private async Task<(Product Variant, Warehouse Warehouse)> SeedAsync(
        int stock,
        int reserved = 0,
        bool trackStock = true,
        bool allowBackorder = false,
        int? backorderLimit = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "GB");
        var root = builder.CreateProductRoot("Widget");
        var variant = builder.CreateProduct("Widget", root, 10m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        var row = builder.CreateProductWarehouse(
            variant, warehouse, stock: stock, trackStock: trackStock, reservedStock: reserved, reorderPoint: 2, reorderQuantity: 25);
        row.AllowBackorder = allowBackorder;
        row.BackorderLimit = backorderLimit;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (variant, warehouse);
    }

    private async Task<Warehouse> AddWarehouseAsync(string name)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse(name, "GB");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return warehouse;
    }

    private async Task BulkAssignAsync(Guid productRootId, Guid warehouseId, Guid? removeWarehouseId = null)
    {
        var result = await _fixture.GetService<IProductCatalogOpsService>().BulkEditProductsAsync(
            new BulkEditProductsParameters
            {
                Request = new BulkEditProductsDto
                {
                    ProductRootIds = [productRootId],
                    AddWarehouseIds = [warehouseId],
                    RemoveWarehouseIds = removeWarehouseId.HasValue ? [removeWarehouseId.Value] : null
                }
            });
        result.Success.ShouldBeTrue(Messages(result));
    }

    private async Task<bool> CanSupplyAsync(Guid variantId, int quantity)
    {
        await using var db = _fixture.CreateDbContext();
        var product = await db.Products.AsNoTracking()
            .Include(p => p.ProductWarehouses).ThenInclude(w => w.Warehouse)
            .Include(p => p.ProductRoot).ThenInclude(r => r.ProductRootWarehouses).ThenInclude(w => w.Warehouse)
            .SingleAsync(p => p.Id == variantId);
        var pick = await _fixture.GetService<IWarehouseService>().SelectWarehouseForProduct(
            new SelectWarehouseForProductParameters
            {
                Product = product,
                ShippingAddress = new Address { CountryCode = "GB" },
                Quantity = quantity
            });
        return pick.Warehouse != null;
    }

    private async Task SetLiveStockAsync(Guid variantId, int stock)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.SingleAsync(x => x.ProductId == variantId)).Stock = stock;
        await db.SaveChangesAsync();
    }

    private async Task SetRootWarehousesAsync(Guid rootId, params Guid[] warehouseIds)
    {
        await using var db = _fixture.CreateDbContext();
        db.ProductRootWarehouses.RemoveRange(db.ProductRootWarehouses.Where(w => w.ProductRootId == rootId));
        await db.SaveChangesAsync();
        db.ProductRootWarehouses.AddRange(warehouseIds.Select((id, index) => new ProductRootWarehouse
        {
            ProductRootId = rootId,
            WarehouseId = id,
            PriorityOrder = index + 1
        }));
        await db.SaveChangesAsync();
    }

    private async Task<ProductVariantDto> ShownAsync(Guid rootId) =>
        (await ProductService.GetProductRootWithDetails(rootId))!.Variants.Single();

    private async Task SaveRootAsync(Guid rootId, UpdateProductRootDto request)
    {
        var result = await ProductService.UpdateProductRoot(rootId, request);
        result.Success.ShouldBeTrue(Messages(result));
    }

    private async Task SetPublishingAsync(Guid rootId, ProductStatus status, DateTime? publishAt, DateTime? unpublishAt = null)
    {
        await using var db = _fixture.CreateDbContext();
        var root = await db.RootProducts.SingleAsync(r => r.Id == rootId);
        root.Status = status;
        root.PublishAtUtc = publishAt;
        root.UnpublishAtUtc = unpublishAt;
        await db.SaveChangesAsync();
    }

    private async Task<ProductWarehouse> RowAsync(Guid variantId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking().SingleAsync(x => x.ProductId == variantId);
    }

    private async Task<ProductWarehouse> RowAtAsync(Guid variantId, Guid warehouseId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == variantId && x.WarehouseId == warehouseId);
    }

    private async Task<List<Guid>> ExclusionsAsync(Guid variantId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.Where(p => p.Id == variantId)
            .SelectMany(p => p.ExcludedShippingOptions.Select(o => o.Id)).ToListAsync();
    }

    private async Task<int> MovementCountAsync(Guid variantId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.InventoryMovements.CountAsync(m => m.ProductId == variantId);
    }

    private async Task<Product> VariantAsync(Guid variantId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.AsNoTracking().SingleAsync(p => p.Id == variantId);
    }

    private async Task<List<Product>> VariantsAsync(Guid rootId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.AsNoTracking().Where(p => p.ProductRootId == rootId).ToListAsync();
    }

    private async Task<ProductRoot> RootAsync(Guid rootId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == rootId);
    }

    private async Task<List<Guid>> WarehouseIdsAsync(Guid rootId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductRootWarehouses.Where(w => w.ProductRootId == rootId).Select(w => w.WarehouseId).ToListAsync();
    }

    private ProductPublishingScheduleJob CreateJob() => new(
        _fixture.GetService<IServiceScopeFactory>(),
        Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run),
        Mock.Of<IServerRoleAccessor>(s => s.CurrentServerRole == ServerRole.Single),
        Mock.Of<ISeedDataInstallationState>(s => s.IsInstalling == false),
        NullLogger<ProductPublishingScheduleJob>.Instance);
}
