using Merchello.Core.BackInStock.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// Somebody changes a record after the last check of the list and before the save. The services of products, discounts
/// and emails compare the old values again while they hold the write lock.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpProposalSaveGuardTests(MerchelloHttpFixture site)
{
    private readonly McpProposalReviewHost _host = new(site);

    [Fact]
    public async Task Product_KeepsTheValueOfTheOtherPerson()
    {
        var (rootId, _) = await ProductAsync();
        var staged = await _host.StageAsync(McpActionKind.UpdateProduct, new { productRootId = rootId, rootUpdates = new { pageTitle = "From the proposal" } });

        var result = await _host.ApplyAsync(staged, () => _host.QueryAsync(db =>
            db.RootProducts.Where(r => r.Id == rootId).ExecuteUpdateAsync(s => s.SetProperty(r => r.PageTitle, "From a colleague"))));

        ShouldBeStopped(result, "pageTitle");
        (await _host.QueryAsync(db => db.RootProducts.Where(r => r.Id == rootId).Select(r => r.PageTitle).SingleAsync())).ShouldBe("From a colleague");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Variant_KeepsTheValueOfTheOtherPerson(bool bulk)
    {
        var (rootId, variantId) = await ProductAsync();
        var staged = bulk
            ? await _host.StageAsync(McpActionKind.BulkCatalogUpdate, new { productIds = new[] { variantId }, priceAdjustment = new { mode = "percent", value = 10 } })
            : await _host.StageAsync(McpActionKind.UpdateProduct, new { productRootId = rootId, variantUpdates = new[] { new { variantId, price = 11m } } });

        var result = await _host.ApplyAsync(staged, () => _host.QueryAsync(db =>
            db.Products.Where(p => p.Id == variantId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Price, 25m))));

        ShouldBeStopped(result, "price");
        (await _host.QueryAsync(db => db.Products.Where(p => p.Id == variantId).Select(p => p.Price).SingleAsync())).ShouldBe(25m);
    }

    [Theory]
    [InlineData("value")]
    [InlineData("a field that the proposal does not change")]
    public async Task Discount_KeepsTheValueOfTheOtherPerson(string field)
    {
        var name = Unique();
        await _host.ChangeAsync(McpActionKind.Discount, new { name, method = "Automatic", category = "AmountOffOrder", valueType = "Percentage", value = 10 });
        var id = await _host.QueryAsync(db => db.Discounts.Where(d => d.Name == name).Select(d => d.Id).SingleAsync());
        var staged = await _host.StageAsync(McpActionKind.Discount, new { id, value = 15 });

        var result = await _host.ApplyAsync(staged, () => _host.QueryAsync(async db =>
        {
            var discount = await db.Discounts.SingleAsync(d => d.Id == id);
            if (field == "value")
            {
                discount.Value = 40m;
            }
            else
            {
                discount.TotalUsageLimit = 3;
            }

            return await db.SaveChangesAsync();
        }));

        ShouldBeStopped(result, field == "value" ? "value" : "totalUsageLimit");
        var saved = await _host.QueryAsync(db => db.Discounts.AsNoTracking().SingleAsync(d => d.Id == id));
        (saved.Value, saved.TotalUsageLimit).ShouldBe(field == "value" ? (40m, null) : (10m, 3));
    }

    [Theory]
    [InlineData("bccExpression")]
    [InlineData("a field that the proposal does not change")]
    public async Task Email_KeepsTheValueOfTheOtherPerson(string field)
    {
        var name = Unique();
        await _host.ChangeAsync(McpActionKind.EmailConfiguration, new
        {
            name, topic = "order.created", templatePath = "OrderConfirmation.cshtml", toExpression = "{{order.customerEmail}}", subjectExpression = "Your order"
        });
        var id = await _host.QueryAsync(db => db.EmailConfigurations.Where(e => e.Name == name).Select(e => e.Id).SingleAsync());
        var staged = await _host.StageAsync(McpActionKind.EmailConfiguration, new { id, bccExpression = "proposal@example.com" });

        var result = await _host.ApplyAsync(staged, () => _host.QueryAsync(async db =>
        {
            var email = await db.EmailConfigurations.SingleAsync(e => e.Id == id);
            if (field == "bccExpression")
            {
                email.BccExpression = "colleague@example.com";
            }
            else
            {
                email.SubjectExpression = "Thank you";
            }

            return await db.SaveChangesAsync();
        }));

        ShouldBeStopped(result, field == "bccExpression" ? "bccExpression" : "subjectExpression");
        var saved = await _host.QueryAsync(db => db.EmailConfigurations.AsNoTracking().SingleAsync(e => e.Id == id));
        (saved.BccExpression, saved.SubjectExpression).ShouldBe(field == "bccExpression" ? ("colleague@example.com", "Your order") : (null, "Thank you"));
    }

    [Theory]
    [InlineData("product")]
    [InlineData("variant")]
    [InlineData("discount")]
    [InlineData("email")]
    public async Task BetweenTheCheckAndTheSave_OtherWritersWait(string record)
    {
        var (rootId, variantId) = await ProductAsync();
        var name = Unique();
        Task<int>? other = null;
        var otherWasFirst = false;

        // Returns no problem, so the save goes on after the other writer had its chance
        string? Check(Func<MerchelloDbContext, Task<int>> write)
        {
            using (ExecutionContext.SuppressFlow())
            {
                other = Task.Run(() => _host.QueryAsync(write));
            }

            otherWasFirst = other.Wait(TimeSpan.FromSeconds(1));
            return null;
        }

        await using var scope = site.Services.CreateAsyncScope();
        var store = await _host.FindStoreAsync(scope.ServiceProvider);
        using var storeScope = McpProposalReviewHost.BeginStoreScope(scope.ServiceProvider, store);
        var products = scope.ServiceProvider.GetRequiredService<IProductService>();
        List<ResultMessage> messages;
        Func<MerchelloDbContext, Task<string?>> readAsync;
        switch (record)
        {
            case "product":
                messages = (await products.UpdateProductRoot(rootId, new UpdateProductRootDto
                {
                    PageTitle = "First",
                    CheckBeforeSave = _ => Check(db => db.RootProducts.Where(r => r.Id == rootId).ExecuteUpdateAsync(s => s.SetProperty(r => r.PageTitle, "Second")))
                })).Messages;
                readAsync = db => db.RootProducts.Where(r => r.Id == rootId).Select(r => r.PageTitle).SingleAsync();
                break;
            case "variant":
                messages = (await products.UpdateVariant(rootId, variantId, new UpdateVariantDto
                {
                    Name = "First",
                    CheckBeforeSave = _ => Check(db => db.Products.Where(p => p.Id == variantId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, "Second")))
                })).Messages;
                readAsync = db => db.Products.Where(p => p.Id == variantId).Select(p => p.Name).SingleAsync();
                break;
            case "discount":
                await _host.ChangeAsync(McpActionKind.Discount, new { name, method = "Automatic", category = "AmountOffOrder", valueType = "Percentage", value = 10 });
                var discountId = await _host.QueryAsync(db => db.Discounts.Where(d => d.Name == name).Select(d => d.Id).SingleAsync());
                messages = (await scope.ServiceProvider.GetRequiredService<IDiscountService>().UpdateAsync(discountId, new UpdateDiscountParameters
                {
                    Description = "First",
                    CheckBeforeSave = _ => Check(db => db.Discounts.Where(d => d.Id == discountId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Description, "Second")))
                })).Messages;
                readAsync = db => db.Discounts.Where(d => d.Id == discountId).Select(d => d.Description).SingleAsync();
                break;
            default:
                await _host.ChangeAsync(McpActionKind.EmailConfiguration, new
                {
                    name, topic = "order.created", templatePath = "OrderConfirmation.cshtml", toExpression = "{{order.customerEmail}}", subjectExpression = "Your order"
                });
                var emailId = await _host.QueryAsync(db => db.EmailConfigurations.Where(e => e.Name == name).Select(e => e.Id).SingleAsync());
                messages = (await scope.ServiceProvider.GetRequiredService<IEmailConfigurationService>().UpdateAsync(new UpdateEmailConfigurationParameters
                {
                    Id = emailId,
                    Name = name,
                    Topic = "order.created",
                    TemplatePath = "OrderConfirmation.cshtml",
                    ToExpression = "{{order.customerEmail}}",
                    SubjectExpression = "First",
                    CheckBeforeSave = _ => Check(db => db.EmailConfigurations.Where(e => e.Id == emailId).ExecuteUpdateAsync(s => s.SetProperty(e => e.SubjectExpression, "Second")))
                })).Messages;
                readAsync = db => db.EmailConfigurations.Where(e => e.Id == emailId).Select(e => (string?)e.SubjectExpression).SingleAsync();
                break;
        }

        messages.Where(m => m.ResultMessageType == ResultMessageType.Error).Select(m => m.Message).ShouldBeEmpty();
        (await other.ShouldNotBeNull()).ShouldBe(1);
        otherWasFirst.ShouldBeFalse("The other writer did not have to wait, so its change was not seen by the check and is lost.");
        (await _host.QueryAsync(readAsync)).ShouldBe("Second");
    }

    [Fact]
    public async Task WithoutAChangeInBetween_TheSameProposalsAreApplied()
    {
        // Control: the interruption itself stops nothing
        var (rootId, variantId) = await ProductAsync();
        var staged = await _host.StageAsync(McpActionKind.UpdateProduct, new
        {
            productRootId = rootId,
            rootUpdates = new { pageTitle = "From the proposal" },
            variantUpdates = new[] { new { variantId, price = 11m } }
        });

        var result = await _host.ApplyAsync(staged, () => Task.CompletedTask);

        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
    }

    [Fact]
    public async Task WhatTheStoreDoesByItself_IsAWarning()
    {
        var (rootId, variantId) = await ProductAsync();
        var warehouseId = await _host.QueryAsync(db => db.ProductWarehouses.Where(w => w.ProductId == variantId).Select(w => w.WarehouseId).SingleAsync());
        var collection = Unique();
        await _host.SeedAsync(data => data.CreateProductCollection(collection).CollectionType = CollectionType.Automated);
        await _host.QueryAsync(async db =>
        {
            db.BackInStockSubscriptions.Add(new BackInStockSubscription { ProductId = variantId, ProductRootId = rootId, Email = "waiting@example.com", Status = BackInStockSubscriptionStatus.Active });
            return await db.SaveChangesAsync();
        });
        try
        {
            var update = await _host.StageAsync(McpActionKind.UpdateProduct, new { productRootId = rootId, variantUpdates = new[] { new { variantId, stockUpdates = new[] { new { warehouseId, stock = 9 } } } } });
            var bulk = await _host.StageAsync(McpActionKind.BulkCatalogUpdate, new { productIds = new[] { variantId }, stockAdjustment = new { warehouseId, mode = "delta", quantity = 2 } });
            var create = await _host.StageAsync(McpActionKind.CreateProduct, new { rootName = Unique(), price = 1m });

            foreach (var proposal in new[] { update, bulk, create })
            {
                proposal.Preview!.Warnings.ShouldContain(w => w.Contains("Automated collections") && w.Contains(collection));
            }

            update.Preview!.Warnings.ShouldContain(w => w.StartsWith("1 customer(s) asked for an email"));
            bulk.Preview!.Warnings.ShouldContain(w => w.StartsWith("1 customer(s) asked for an email"));
        }
        finally
        {
            // Other tests of this site compare the whole database
            await _host.QueryAsync(db => db.ProductCollections.Where(c => c.Name == collection).ExecuteDeleteAsync());
        }
    }

    private static void ShouldBeStopped(McpProposalExecutionResult result, string field)
    {
        result.Succeeded.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain($"Somebody changed {field}");
        result.ErrorMessage!.ShouldContain("Nothing was saved");
    }

    private async Task<(Guid RootId, Guid VariantId)> ProductAsync()
    {
        (Guid, Guid) ids = default;
        await _host.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse(Unique(), "GB");
            var root = data.CreateProductRoot(Unique());
            var product = data.CreateProduct("Only", root, 10m);
            product.Sku = Unique();
            data.AddWarehouseToProductRoot(root, warehouse);
            data.CreateProductWarehouse(product, warehouse, 5);
            ids = (root.Id, product.Id);
        });
        return ids;
    }

    private static string Unique() => $"Guard {Guid.NewGuid().ToString("N")[..12]}";
}
