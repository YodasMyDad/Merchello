using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Notifications.TaxGroup;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Notifications;

/// <summary>
/// A site's handler can stop or adjust a change before it is saved. It may take long, for example because it asks another
/// system, so nothing may be locked in the database while it runs.
/// </summary>
[Collection("Integration Tests")]
public class CancelableNotificationTests(SiteHandlersFixture fixture) : IClassFixture<SiteHandlersFixture>
{
    private const string Adjusted = "Set by the site";
    private const string Reason = "Stopped by the site";

    public static TheoryData<string> Changes =>
    [
        "tax group update", "tax group delete", "product create", "product update", "product bulk edit", "product clone", "product delete",
        "payment", "manual payment", "batch payment",
        "checkout invoice", "checkout order", "checkout order save", "manual order"
    ];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task WhileTheHandlerRuns_OtherRequestsCanSave_AndTheChangeGoesOn(string change)
    {
        var othersCanSave = new List<bool>();

        var (succeeded, error) = await RunAsync(change, async _ => othersCanSave.Add(await CanAnotherRequestSaveAsync()));

        othersCanSave.ShouldNotBeEmpty();
        othersCanSave.ShouldAllBe(canSave => canSave);
        succeeded.ShouldBeTrue(error);
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task AHandlerCanStopTheChange_AndNothingIsSaved(string change)
    {
        string? before = null;

        var (succeeded, error) = await RunAsync(change, async notification =>
        {
            before ??= await DescribeDatabaseAsync();
            notification.CancelOnHandlerError(Reason);
        });

        succeeded.ShouldBeFalse();
        error.ShouldNotBeNull().ShouldContain(Reason);
        (await DescribeDatabaseAsync()).ShouldBe(before.ShouldNotBeNull());
    }

    [Fact]
    public async Task WhatAHandlerAdjusts_IsSaved()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        fixture.Handlers.On<TaxGroupSavingNotification>(n => Do(() => n.TaxGroup.Name = Adjusted));
        fixture.Handlers.On<PaymentCreatingNotification>(n => Do(() => n.Payment.Description = Adjusted));
        fixture.Handlers.On<InvoiceSavingNotification>(n => Do(() => n.Invoice.PurchaseOrder = Adjusted));
        fixture.Handlers.On<ProductCreatingNotification>(n => Do(() => n.Product.RootName = Adjusted));

        foreach (var change in (Func<Task<(bool Succeeded, string? Error)>>[])
                 [UpdateTaxGroupAsync, PayAsync, PayManuallyAsync, PayBatchAsync, CreateProductAsync, CreateManualOrderAsync])
        {
            var (succeeded, error) = await change();
            succeeded.ShouldBeTrue(error);
        }

        await using var db = fixture.CreateDbContext();
        (await db.TaxGroups.CountAsync(t => t.Name == Adjusted)).ShouldBe(1);
        (await db.Payments.AsNoTracking().Select(p => p.Description).ToListAsync()).ShouldBe([Adjusted, Adjusted, Adjusted]);
        (await db.RootProducts.CountAsync(p => p.RootName == Adjusted)).ShouldBe(1);
        (await db.Invoices.CountAsync(i => i.PurchaseOrder == Adjusted)).ShouldBe(1);
    }

    [Fact]
    public async Task ProductSavingHandlerMutations_AcrossScalarsAndRelations_ArePersistedForUpdateAndBulkEdit()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();

        var data = fixture.CreateDataBuilder();
        var tax = data.CreateTaxGroup("Tax", 10m);
        var type = data.CreateProductType("Type");
        var warehouse1 = data.CreateWarehouse("Main", "GB");
        var warehouse2 = data.CreateWarehouse("Secondary", "GB");
        var collection = data.CreateProductCollection("Featured");
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var created = await fixture.GetService<IProductService>().CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Desk Lamp",
            TaxGroupId = tax.Id,
            ProductTypeId = type.Id,
            WarehouseIds = [warehouse1.Id],
            DefaultVariant = new CreateVariantDto { Sku = "DL-1", Price = 25m }
        });
        created.Success.ShouldBeTrue();
        var rootId = created.ResultObject!.Id;

        fixture.Handlers.On<ProductSavingNotification>(n => Do(() =>
        {
            n.Product.RootName = Adjusted;
            n.Product.Vendor = "HandlerVendor";
            n.Product.ExtendedData["HandlerNote"] = "enriched";
            var variant = n.Product.Products.Single();
            variant.Price = 42m;
            n.Product.ProductRootCollections.Add(new ProductRootCollection
            {
                ProductRootId = n.Product.Id,
                CollectionId = collection.Id,
                SortOrder = 7,
                IsAutomatic = false
            });
            n.Product.ProductRootTags.Add(new ProductRootTag
            {
                ProductRootId = n.Product.Id,
                ProductTag = new ProductTag { Name = "HandlerTag", NormalizedName = "handlertag" }
            });
            n.Product.ProductRootWarehouses.Add(new ProductRootWarehouse
            {
                ProductRootId = n.Product.Id,
                WarehouseId = warehouse2.Id,
                PriorityOrder = 2
            });
            variant.ProductWarehouses.Add(new ProductWarehouse
            {
                ProductId = variant.Id,
                WarehouseId = warehouse2.Id,
                Stock = 15,
                TrackStock = true
            });
        }));

        var update = await fixture.GetService<IProductService>().UpdateProductRoot(rootId, new UpdateProductRootDto
        {
            RootName = "Requested Name"
        });
        update.Success.ShouldBeTrue(string.Join("; ", update.Messages.Select(m => m.Message)));

        await using (var db = fixture.CreateDbContext())
        {
            var saved = await db.RootProducts
                .Include(r => r.Products).ThenInclude(v => v.ProductWarehouses)
                .Include(r => r.ProductRootCollections)
                .Include(r => r.ProductRootTags).ThenInclude(rt => rt.ProductTag)
                .Include(r => r.ProductRootWarehouses)
                .SingleAsync(r => r.Id == rootId);

            saved.RootName.ShouldBe(Adjusted);
            saved.Vendor.ShouldBe("HandlerVendor");
            saved.ExtendedData["HandlerNote"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("enriched");
            saved.Products.Single().Price.ShouldBe(42m);
            saved.ProductRootCollections.Select(c => c.CollectionId).ShouldContain(collection.Id);
            saved.ProductRootTags.Select(t => t.ProductTag.NormalizedName).ShouldContain("handlertag");
            saved.ProductRootWarehouses.Select(w => w.WarehouseId).ShouldContain(warehouse2.Id);
            saved.Products.Single().ProductWarehouses.Single(w => w.WarehouseId == warehouse2.Id).Stock.ShouldBe(15);
        }

        fixture.ResetMocks();
        fixture.Handlers.On<ProductSavingNotification>(n => Do(() =>
        {
            n.Product.Vendor = "BulkHandlerVendor";
            n.Product.ExtendedData["BulkKey"] = "yes";
            n.Product.ProductRootCollections.Clear();
            n.Product.ProductRootTags.Clear();
        }));

        var bulk = await fixture.GetService<IProductCatalogOpsService>().BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [rootId],
                Status = ProductStatus.Archived
            }
        });
        bulk.Success.ShouldBeTrue(string.Join("; ", bulk.Messages.Select(m => m.Message)));
        bulk.ResultObject!.ProcessedRootCount.ShouldBe(1);

        await using (var db = fixture.CreateDbContext())
        {
            var saved = await db.RootProducts
                .Include(r => r.ProductRootCollections)
                .Include(r => r.ProductRootTags)
                .SingleAsync(r => r.Id == rootId);

            saved.Status.ShouldBe(ProductStatus.Archived);
            saved.Vendor.ShouldBe("BulkHandlerVendor");
            saved.ExtendedData["BulkKey"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("yes");
            saved.ProductRootCollections.ShouldBeEmpty();
            saved.ProductRootTags.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AHandlerSeesTheNumberOfAManualOrder_AndCanGiveItsOwn_UnlessItIsTaken()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        string? own = null;
        var seen = new List<string>();
        SetNumber(() => own, seen);

        (await CreateManualOrderAsync()).Succeeded.ShouldBeTrue();
        own = "OWN-1";
        (await CreateManualOrderAsync()).Succeeded.ShouldBeTrue();
        (await CreateManualOrderAsync()).Succeeded.ShouldBeTrue();

        await using var db = fixture.CreateDbContext();
        var numbers = await db.Invoices.Select(i => i.InvoiceNumber).ToListAsync();
        numbers.Count.ShouldBe(3);
        numbers.ShouldBeUnique();
        numbers.ShouldContain("OWN-1");
        numbers.ShouldContain(seen[0]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("OWN-1")]
    public async Task AHandlerSeesTheNumberOfACheckoutOrder_AndCanGiveItsOwn(string? own)
    {
        var seen = new List<string>();

        (await CheckoutAsync(() => SetNumber(() => own, seen))).Succeeded.ShouldBeTrue();

        await using var db = fixture.CreateDbContext();
        (await db.Invoices.Select(i => i.InvoiceNumber).SingleAsync()).ShouldBe(own ?? seen.Single());
    }

    private void SetNumber(Func<string?> getOwn, List<string> seen) => fixture.Handlers.On<InvoiceSavingNotification>(n => Do(() =>
    {
        seen.Add(n.Invoice.InvoiceNumber);
        n.Invoice.InvoiceNumber = getOwn() ?? n.Invoice.InvoiceNumber;
    }));

    private async Task<(bool Succeeded, string? Error)> RunAsync(string change, Func<IFailClosedCancelableNotification, Task> handle)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        switch (change)
        {
            case "tax group update":
                On<TaxGroupSavingNotification>();
                return await UpdateTaxGroupAsync();
            case "tax group delete":
                On<TaxGroupDeletingNotification>();
                var group = await fixture.GetService<ITaxService>().CreateTaxGroup("Old", 20m);
                return Outcome(await fixture.GetService<ITaxService>().DeleteTaxGroup(group.ResultObject!.Id));
            case "product create":
                On<ProductCreatingNotification>();
                return await CreateProductAsync();
            case "product update":
                var updateTarget = await SaveProductAsync();
                On<ProductSavingNotification>();
                return Outcome(await fixture.GetService<IProductService>().UpdateProductRoot(updateTarget, new UpdateProductRootDto { RootName = "Updated Lamp" }));
            case "product bulk edit":
                var bulkTarget = await SaveProductAsync();
                On<ProductSavingNotification>();
                var bulkResult = await fixture.GetService<IProductCatalogOpsService>().BulkEditProductsAsync(new BulkEditProductsParameters
                {
                    Request = new BulkEditProductsDto
                    {
                        ProductRootIds = [bulkTarget],
                        Vendor = "BulkVendor"
                    }
                });
                var bulkFailed = bulkResult.ResultObject?.Errors.FirstOrDefault();
                return bulkResult.Success && bulkResult.ResultObject?.ProcessedRootCount == 1
                    ? (true, null)
                    : (false, bulkFailed ?? string.Join("; ", bulkResult.Messages.Select(m => m.Message)));
            case "product clone":
                var source = await SaveProductAsync();
                On<ProductCreatingNotification>();
                return Outcome(await fixture.GetService<IProductCatalogOpsService>().CloneProductAsync(new CloneProductParameters { SourceProductRootId = source, NewRootName = "Copy", SkuSuffix = "-2" }));
            case "product delete":
                var product = await SaveProductAsync();
                On<ProductDeletingNotification>();
                return Outcome(await fixture.GetService<IProductService>().DeleteProductRoot(product));
            case "payment":
                On<PaymentCreatingNotification>();
                return await PayAsync();
            case "manual payment":
                On<PaymentCreatingNotification>();
                return await PayManuallyAsync();
            case "batch payment":
                On<PaymentCreatingNotification>();
                return await PayBatchAsync();
            case "checkout invoice":
                return await CheckoutAsync(On<InvoiceSavingNotification>);
            case "checkout order":
                return await CheckoutAsync(On<OrderCreatingNotification>);
            case "checkout order save":
                return await CheckoutAsync(On<OrderSavingNotification>);
            default:
                On<InvoiceSavingNotification>();
                return await CreateManualOrderAsync();
        }

        void On<T>() where T : IFailClosedCancelableNotification => fixture.Handlers.On<T>(notification => handle(notification));
    }

    /// <summary>On SQLite this waits for any open write transaction, on SQL Server only for one on the same rows.</summary>
    private async Task<bool> CanAnotherRequestSaveAsync()
    {
        var save = Together.StartRequest(async () =>
        {
            await using var db = fixture.CreateDbContext();
            db.TaxGroups.Add(new TaxGroup { Id = Guid.NewGuid(), Name = "Other request", TaxPercentage = 1m });
            return await db.SaveChangesAsync() == 1;
        });
        return await Task.WhenAny(save, Task.Delay(TimeSpan.FromSeconds(5))) == save && await save;
    }

    private async Task<string> DescribeDatabaseAsync()
    {
        await using var db = fixture.CreateDbContext();
        var groups = string.Join(",", await db.TaxGroups.OrderBy(t => t.Id).Select(t => t.Name + t.TaxPercentage).ToListAsync());
        var roots = string.Join(",", await db.RootProducts.OrderBy(p => p.Id).Select(p => $"{p.RootName}|{p.Vendor}|{p.Status}").ToListAsync());
        return $"taxes {groups} products {await db.RootProducts.CountAsync()}/{await db.Products.CountAsync()}[{roots}] " +
               $"invoices {await db.Invoices.CountAsync()} orders {await db.Orders.CountAsync()} payments {await db.Payments.CountAsync()}";
    }

    private async Task<(bool Succeeded, string? Error)> UpdateTaxGroupAsync()
    {
        var taxes = fixture.GetService<ITaxService>();
        var group = await taxes.CreateTaxGroup("Standard", 20m);
        return Outcome(await taxes.UpdateTaxGroup(group.ResultObject!.Id, "Reduced", 5m));
    }

    private async Task<(bool Succeeded, string? Error)> PayAsync() => Outcome(await fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
    {
        InvoiceId = await SaveInvoiceAsync(),
        ProviderAlias = "manual",
        TransactionId = Guid.NewGuid().ToString("N"),
        Amount = 10m
    }));

    private async Task<(bool Succeeded, string? Error)> PayManuallyAsync() => Outcome(await fixture.GetService<IPaymentService>().RecordManualPaymentAsync(new RecordManualPaymentParameters
    {
        InvoiceId = await SaveInvoiceAsync(),
        Amount = 10m,
        PaymentMethod = "Cash"
    }));

    private async Task<(bool Succeeded, string? Error)> PayBatchAsync() => Outcome(await fixture.GetService<IPaymentService>().BatchMarkAsPaidAsync(new BatchMarkAsPaidParameters
    {
        InvoiceIds = [await SaveInvoiceAsync()],
        PaymentMethod = "Cash"
    }));

    private async Task<(bool Succeeded, string? Error)> CreateProductAsync()
    {
        var data = fixture.CreateDataBuilder();
        var tax = data.CreateTaxGroup("Tax", 0m);
        var type = data.CreateProductType("Type");
        var warehouse = data.CreateWarehouse("Main", "GB");
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return Outcome(await fixture.GetService<IProductService>().CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Lamp",
            TaxGroupId = tax.Id,
            ProductTypeId = type.Id,
            WarehouseIds = [warehouse.Id],
            DefaultVariant = new CreateVariantDto { Sku = Guid.NewGuid().ToString("N")[..8], Price = 10m }
        }));
    }

    private async Task<Guid> SaveProductAsync()
    {
        var (succeeded, error) = await CreateProductAsync();
        succeeded.ShouldBeTrue(error);
        await using var db = fixture.CreateDbContext();
        return await db.RootProducts.Select(p => p.Id).SingleAsync();
    }

    private async Task<Guid> SaveInvoiceAsync()
    {
        var data = fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 10m);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return invoice.Id;
    }

    private async Task<(bool Succeeded, string? Error)> CreateManualOrderAsync()
    {
        var data = fixture.CreateDataBuilder();
        data.CreateShippingOption("Post", data.CreateWarehouse("Main", "GB"), fixedCost: 0m);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var address = new AddressDto { Name = "A", Email = "a@example.com", AddressOne = "1", TownCity = "London", PostalCode = "E1 1AA", CountryCode = "GB" };
        var result = await fixture.GetService<IInvoiceService>().CreateManualOrderAsync(
            new CreateManualOrderDto { BillingAddress = address, ShippingAddress = address }, authorId: null, authorName: "Sam");
        return (result.Success, result.ErrorMessage);
    }

    private async Task<(bool Succeeded, string? Error)> CheckoutAsync(Action? beforeTheOrder = null)
    {
        var driver = new CheckoutPaymentTestDriver(fixture);
        await driver.StartCheckoutAsync();
        beforeTheOrder?.Invoke();
        var basket = await fixture.GetService<ICheckoutService>().GetBasket(new GetBasketParameters());
        return Outcome(await driver.Invoices.CreateOrderFromBasketAsync(basket!, await driver.Sessions.GetSessionAsync(driver.BasketId)));
    }

    private static (bool Succeeded, string? Error) Outcome<T>(CrudResult<T> result) =>
        (result.Success, string.Join("; ", result.Messages.Select(m => m.Message)));

    private static Task Do(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}
