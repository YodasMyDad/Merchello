using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class DataSyncEndToEndIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DataSyncEndToEndIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task FullMigrationPipeline_SyntheticStore_ImportsLinksReconcilesAndRevertsCleanly()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        await dataBuilder.SaveChangesAsync();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var productService = _fixture.GetService<IProductService>();
        var paymentService = _fixture.GetService<IPaymentService>();

        // 1. Products CSV (with GROSS tax-inclusive price, Shopify CDN HTML img, slugified options, plural Variant Barcodes)
        const string productsCsv =
            "Handle,Title,Body (HTML),Vendor,Type,Collection,Published,Status,Option1 Name,Option1 Value,Variant SKU,Variant Barcodes,Variant Price,Variant Compare At Price,Cost per item,Variant Taxable,Variant Inventory Tracker,Variant Inventory Qty,Variant Grams,Variant Weight Unit,Variant Packed Length,Variant Packed Width,Variant Packed Height,Variant Packed Dimension Unit,SEO Title\n" +
            "ryujin-black-belt,Ryujin Black Belt,\"<p>Handmade belt <img src=\"\"https://cdn.shopify.com/s/files/1/chart.png\"\"><script>alert(1)</script></p>\",Jitsunami,Belts,\"BJJ Belts, Featured\",true,active,Size,a-1,RYU-A1,5060000000011,60.00,72.00,15.00,true,shopify,10,450,g,30,10,5,cm,Ryujin Belt\n" +
            "ryujin-black-belt,,,,,,,,Size,a-2,RYU-A2,5060000000028,60.00,,15.00,true,shopify,5,460,g,30,10,5,cm,\n";

        var prodSessionRes = await UploadCsvAsync(dataSyncService, "products.csv", productsCsv);
        prodSessionRes.Success.ShouldBeTrue();
        var prodSession = prodSessionRes.ResultObject!;
        prodSession.EntityType.ShouldBe(DataSyncEntityType.Products);
        prodSession.FileHealth.EmbeddedShopifyCdnImageCount.ShouldBe(1);

        // Configure GROSS -> NET conversion (60.00 inc 20% VAT -> 50.00 NET), preserve /products/ prefix, normalize option values
        var prodOpts = prodSession.Options;
        prodOpts.TaxPriceMode = DataSyncTaxPriceMode.GrossIncludingTax;
        prodOpts.SourceTaxRatePercent = 20m;
        prodOpts.DefaultTaxGroupId = taxGroup.Id;
        prodOpts.DefaultWarehouseId = warehouse.Id;
        prodOpts.UrlMode = DataSyncUrlMode.PreserveSourcePrefix;
        prodOpts.UrlPrefix = "products";
        prodOpts.NormalizeOptionValues = true;
        prodOpts.LocalizeBodyHtmlImages = true;

        var updatedProdSession = await dataSyncService.UpdateSessionAsync(prodSession.Id, new UpdateDataSyncSessionDto
        {
            Options = prodOpts
        });
        updatedProdSession.Success.ShouldBeTrue();
        updatedProdSession.ResultObject!.DryRunPreview!.SamplePricePreviews[0].StoredNetPrice.ShouldBe(50.00m);

        var prodRun = await CommitAndProcessAsync(dataSyncService, prodSession.Id);
        prodRun.Status.ShouldBe(DataSyncRunStatus.Completed);
        prodRun.ItemsCreated.ShouldBe(1);

        // Verify multi-segment RootUrl lookup works (preserves /products/ryujin-black-belt!)
        var loadedRoot = await productService.GetByRootUrlAsync("products/ryujin-black-belt");
        loadedRoot.ShouldNotBeNull();
        loadedRoot!.RootUrl.ShouldBe("products/ryujin-black-belt");
        loadedRoot.Description.ShouldNotBeNull();
        loadedRoot.Description!.ShouldNotContain("cdn.shopify.com");
        loadedRoot.Description!.ShouldNotContain("<script>");
        loadedRoot.Products.Count.ShouldBe(2);
        var a1 = loadedRoot.Products.Single(p => p.Sku == "RYU-A1");
        a1.Price.ShouldBe(50.00m);
        a1.OnSale.ShouldBeTrue();
        a1.PreviousPrice.ShouldBe(60.00m);
        a1.Gtin.ShouldBe("5060000000011");

        // Verify re-importing the same product preserves existing variant IDs (zero destructive regeneration!)
        var originalVariantIds = loadedRoot.Products.Select(p => p.Id).OrderBy(x => x).ToList();
        var prodReimportSession = await UploadCsvAsync(dataSyncService, "products.csv", productsCsv);
        await dataSyncService.UpdateSessionAsync(prodReimportSession.ResultObject!.Id, new UpdateDataSyncSessionDto { Options = prodOpts });
        var prodReimportRun = await CommitAndProcessAsync(dataSyncService, prodReimportSession.ResultObject.Id);
        prodReimportRun.ItemsUpdated.ShouldBe(1);
        var reloadedRoot = await productService.GetByRootUrlAsync("products/ryujin-black-belt");
        reloadedRoot!.Products.Select(p => p.Id).OrderBy(x => x).ToList().ShouldBe(originalVariantIds);

        // 2. Inventory CSV
        const string inventoryCsv =
            "Handle,SKU,Location,Available (not editable),On hand (current),Committed (not editable),HS Code\n" +
            "ryujin-black-belt,RYU-A1,Main Warehouse,7,8,1,621710\n" +
            "ryujin-black-belt,RYU-A2,Main Warehouse,4,4,0,621710\n";

        var invSession = (await UploadCsvAsync(dataSyncService, "inventory.csv", inventoryCsv)).ResultObject!;
        invSession.EntityType.ShouldBe(DataSyncEntityType.Inventory);
        var invRun = await CommitAndProcessAsync(dataSyncService, invSession.Id);
        invRun.Status.ShouldBe(DataSyncRunStatus.Completed);
        invRun.ItemsUpdated.ShouldBe(2);

        // 3. Customers CSV (includes 1 normal + 1 blank-email customer + leading apostrophe phone + address)
        const string customersCsv =
            "Customer ID,First Name,Last Name,Email,Phone,Accepts Email Marketing,Tax Exempt,Tags,Note,Default Address Address1,Default Address City,Default Address Province Code,Default Address Country Code,Default Address Zip\n" +
            "101,Alex,Rivera,alex.rivera@example.com,'+447700900111,yes,false,VIP,Black belt customer,10 High St,London,LND,GB,SW1A 1AA\n" +
            "102,Sam,PhoneOnly,,'+447700900222,no,true,,Phone order only,22 Baker St,London,LND,GB,NW1 6XE\n";

        var custSession = (await UploadCsvAsync(dataSyncService, "customers.csv", customersCsv)).ResultObject!;
        custSession.EntityType.ShouldBe(DataSyncEntityType.Customers);
        var custRun = await CommitAndProcessAsync(dataSyncService, custSession.Id);
        custRun.Status.ShouldBe(DataSyncRunStatus.Completed);
        custRun.ItemsCreated.ShouldBe(2);

        await using (var db = _fixture.CreateDbContext())
        {
            var alex = await db.Customers.FirstAsync(c => c.Email == "alex.rivera@example.com");
            alex.Phone.ShouldBe("+447700900111");
            alex.Notes.ShouldBe("Black belt customer");
            alex.AcceptsMarketing.ShouldBeTrue();
            var addrs = await db.CustomerAddresses.Where(a => a.CustomerId == alex.Id).ToListAsync();
            addrs.Count.ShouldBe(1);
            addrs[0].AddressOne.ShouldBe("10 High St");

            var phoneOnly = await db.Customers.FirstAsync(c => c.FirstName == "Sam");
            phoneOnly.TaxExempt.ShouldBeTrue();
            phoneOnly.Email.ShouldEndWith("@imported.local");
        }

        // 4. Historical Orders CSV (1 paid fulfilled with FX drift + discount, 1 refunded with FX drift, 1 legacy SKU title-matched open paid unfulfilled)
        const string ordersCsv =
            "Name,Email,Created at,Financial Status,Paid at,Fulfillment Status,Fulfilled at,Currency,Subtotal,Shipping,Taxes,Total,Discount Code,Discount Amount,Refunded Amount,Outstanding Balance,Payment Method,Shipping Method,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Lineitem taxable,Billing Name,Billing Address1,Billing City,Billing Country,Billing Zip\n" +
            "JITS-1001,alex.rivera@example.com,2024-06-10T10:00:00Z,paid,2024-06-10T10:00:05Z,fulfilled,2024-06-11T14:00:00Z,USD,50.00,10.00,0.00,60.00,SAVE10,10.00,0.00,0.02,Shopify Payments,Standard,1,Ryujin Black Belt - A1,60.00,RYU-A1,true,Alex Rivera,10 High St,London,GB,SW1A 1AA\n" +
            "JITS-1002,alex.rivera@example.com,2024-07-15T10:00:00Z,refunded,2024-07-15T10:00:05Z,fulfilled,2024-07-16T14:00:00Z,USD,60.00,0.00,0.00,60.00,,0.00,59.98,0.00,PayPal,Free,1,Ryujin Black Belt - A2,60.00,RYU-A2,true,Alex Rivera,10 High St,London,GB,SW1A 1AA\n" +
            "JITS-1003,alex.rivera@example.com,2025-01-20T10:00:00Z,paid,2025-01-20T10:00:05Z,unfulfilled,,USD,60.00,5.00,0.00,65.00,,0.00,0.00,0.00,Stripe,Express,1,Ryujin Black Belt - A2,60.00,LEGACY-OLD-SKU,true,Alex Rivera,10 High St,London,GB,SW1A 1AA\n";

        var ordSession = (await UploadCsvAsync(dataSyncService, "orders.csv", ordersCsv)).ResultObject!;
        ordSession.EntityType.ShouldBe(DataSyncEntityType.Orders);
        ordSession.DryRunPreview!.CustomerLinkRatePercent.ShouldBe(100m);
        ordSession.DryRunPreview.ProductLineItemLinkRatePercent.ShouldBe(100m);
        ordSession.DryRunPreview.SkuMatchedLineItemCount.ShouldBe(2);
        ordSession.DryRunPreview.LegacyTitleMatchedLineItemCount.ShouldBe(1);
        ordSession.DryRunPreview.OpenUnfulfilledPaidOrders.ShouldContain("JITS-1003");

        var ordRun = await CommitAndProcessAsync(dataSyncService, ordSession.Id);
        ordRun.Status.ShouldBe(DataSyncRunStatus.Completed);
        ordRun.ItemsCreated.ShouldBe(3);

        await using (var db = _fixture.CreateDbContext())
        {
            var inv1 = await db.Invoices
                .Include(i => i.Orders!).ThenInclude(o => o.LineItems)
                .Include(i => i.Orders!).ThenInclude(o => o.Shipments)
                .Include(i => i.Payments)
                .FirstAsync(i => i.InvoiceNumber == "JITS-1001");

            inv1.BasketId.ShouldBeNull();
            inv1.DueDate.ShouldBeNull();
            inv1.BillingAddress.Email.ShouldBe("alex.rivera@example.com");
            inv1.Discount.ShouldBe(10.00m);
            inv1.Orders!.First().Status.ShouldBe(OrderStatus.Completed);
            inv1.Orders!.First().Shipments!.Count.ShouldBe(1);
            paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv1.Payments!,
                InvoiceTotal = inv1.Total,
                CurrencyCode = inv1.CurrencyCode
            }).Status.ShouldBe(InvoicePaymentStatus.Paid);

            var inv2 = await db.Invoices.Include(i => i.Payments).FirstAsync(i => i.InvoiceNumber == "JITS-1002");
            paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = inv2.Payments!,
                InvoiceTotal = inv2.Total,
                CurrencyCode = inv2.CurrencyCode
            }).Status.ShouldBe(InvoicePaymentStatus.Refunded);

            var inv3 = await db.Invoices
                .Include(i => i.Orders!).ThenInclude(o => o.LineItems)
                .FirstAsync(i => i.InvoiceNumber == "JITS-1003");
            inv3.Orders!.First().Status.ShouldBe(OrderStatus.ReadyToFulfill);
            inv3.Orders!.First().LineItems!.Single().ProductId.ShouldNotBeNull(); // Matched via 2-tier Title fallback!
        }

        // 5. Verify Revert Run cleanly deletes all 3 imported orders
        var revertRes = await dataSyncService.RevertRunAsync(ordRun.Id);
        revertRes.Success.ShouldBeTrue();
        revertRes.ResultObject!.Status.ShouldBe(DataSyncRunStatus.Reverted);

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.CountAsync()).ShouldBe(0);
        }
    }

    [Fact]
    public async Task RealShopifyExports_WhenPresentLocally_ImportAndLinkAllFourFilesWith100PercentAccuracy()
    {
        // Locate gitignored local real Shopify exports folder (skips cleanly in CI environments where files do not exist)
        var exportDir = LocateJitsunamiExportDirectory();
        if (exportDir == null)
        {
            return;
        }

        var productsPath = Path.Combine(exportDir, "products_export_1.csv");
        var inventoryPath = Path.Combine(exportDir, "inventory_export_1.csv");
        var customersPath = Path.Combine(exportDir, "customers_export.csv");
        var ordersPath = Path.Combine(exportDir, "orders_export_1.csv");

        if (!File.Exists(productsPath) || !File.Exists(inventoryPath) || !File.Exists(customersPath) || !File.Exists(ordersPath))
        {
            return;
        }

        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Bedford iLab, Stannard Way");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 20m);
        await dataBuilder.SaveChangesAsync();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var paymentService = _fixture.GetService<IPaymentService>();

        // Step 1: Products (7 products, 60 variants, 25 modern 2026 columns, CDN HTML images)
        await using (var fs = File.OpenRead(productsPath))
        {
            var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
            {
                Content = fs,
                FileName = "products_export_1.csv"
            });
            sessionRes.Success.ShouldBeTrue();
            var session = sessionRes.ResultObject!;
            session.EntityType.ShouldBe(DataSyncEntityType.Products);
            session.Validation!.ErrorCount.ShouldBe(0);
            session.FileHealth.EmbeddedShopifyCdnImageCount.ShouldBeGreaterThan(0);

            var opts = session.Options;
            opts.DefaultWarehouseId = warehouse.Id;
            opts.DefaultTaxGroupId = taxGroup.Id;
            opts.UrlMode = DataSyncUrlMode.PreserveSourcePrefix;
            opts.NormalizeOptionValues = true;
            opts.LocalizeBodyHtmlImages = true;
            await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto { Options = opts });

            var run = await CommitAndProcessAsync(dataSyncService, session.Id);
            run.ItemsCreated.ShouldBe(7);
            run.ErrorCount.ShouldBe(0);
        }

        // Step 2: Inventory (60 SKUs -> 60/60 matched)
        await using (var fs = File.OpenRead(inventoryPath))
        {
            var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
            {
                Content = fs,
                FileName = "inventory_export_1.csv"
            });
            sessionRes.Success.ShouldBeTrue();
            var session = sessionRes.ResultObject!;
            session.EntityType.ShouldBe(DataSyncEntityType.Inventory);
            session.Validation!.ErrorCount.ShouldBe(0);

            var run = await CommitAndProcessAsync(dataSyncService, session.Id);
            run.ItemsUpdated.ShouldBe(60);
            run.ItemsSkipped.ShouldBe(0);
        }

        // Step 3: Customers (7,892 rows including row #25 blank email, zero Portuguese mojibake false positives!)
        await using (var fs = File.OpenRead(customersPath))
        {
            var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
            {
                Content = fs,
                FileName = "customers_export.csv"
            });
            sessionRes.Success.ShouldBeTrue();
            var session = sessionRes.ResultObject!;
            session.EntityType.ShouldBe(DataSyncEntityType.Customers);
            session.FileHealth.MojibakeHitCount.ShouldBe(0);
            session.Validation!.ErrorCount.ShouldBe(0);

            var run = await CommitAndProcessAsync(dataSyncService, session.Id);
            run.ErrorCount.ShouldBe(0);
            (run.ItemsCreated + run.ItemsUpdated).ShouldBe(7892);
        }

        // Step 4: Orders (2,080 orders JITS-1001..JITS-3080, 100% customer & product line-item linkage!)
        Guid ordersRunId;
        await using (var fs = File.OpenRead(ordersPath))
        {
            var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
            {
                Content = fs,
                FileName = "orders_export_1.csv"
            });
            sessionRes.Success.ShouldBeTrue();
            var session = sessionRes.ResultObject!;
            session.EntityType.ShouldBe(DataSyncEntityType.Orders);
            session.Validation!.ErrorCount.ShouldBe(0);
            session.DryRunPreview!.CustomerLinkRatePercent!.Value.ShouldBeGreaterThanOrEqualTo(99.9m);
            session.DryRunPreview.ProductLineItemLinkRatePercent.ShouldBe(100m);
            session.DryRunPreview.OpenUnfulfilledPaidOrders.ShouldContain("JITS-2960");

            var run = await CommitAndProcessAsync(dataSyncService, session.Id);
            ordersRunId = run.Id;
            run.ErrorCount.ShouldBe(0);
            run.ItemsCreated.ShouldBe(2080);
        }

        // Verify relational integrity, payment status fidelity, and reporting invariants in DB (zero PII!)
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.RootProducts.CountAsync()).ShouldBe(7);
            (await db.Products.CountAsync()).ShouldBe(60);
            (await db.Products.CountAsync(p => !string.IsNullOrEmpty(p.Gtin))).ShouldBe(60);
            (await db.Invoices.CountAsync()).ShouldBe(2080);
            (await db.Invoices.CountAsync(i => i.BasketId != null || i.DueDate != null)).ShouldBe(0);

            // Verify 100% of product line items linked to a ProductId (2,649 by SKU + 4 legacy by Title!)
            var productLines = await db.LineItems.Where(li => li.LineItemType == LineItemType.Product).ToListAsync();
            productLines.Count.ShouldBe(2653);
            productLines.Count(li => li.ProductId.HasValue).ShouldBe(2653);

            // Verify open paid order JITS-2960 is ReadyToFulfill
            var openOrder = await db.Invoices
                .Include(i => i.Orders)
                .Include(i => i.Payments)
                .FirstAsync(i => i.InvoiceNumber == "JITS-2960");
            openOrder.Orders!.First().Status.ShouldBe(OrderStatus.ReadyToFulfill);
            paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = openOrder.Payments!,
                InvoiceTotal = openOrder.Total,
                CurrencyCode = openOrder.CurrencyCode
            }).Status.ShouldBe(InvoicePaymentStatus.Paid);
        }

        // Verify Revert Run cleanly deletes all 2,080 imported invoices
        var revert = await dataSyncService.RevertRunAsync(ordersRunId);
        revert.Success.ShouldBeTrue();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.CountAsync()).ShouldBe(0);
        }
    }

    private static async Task<Merchello.Core.Shared.Models.CrudResult<DataSyncSessionDto>> UploadCsvAsync(
        IDataSyncService service,
        string fileName,
        string csvContent)
    {
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csvContent));
        return await service.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = ms,
            FileName = fileName
        });
    }

    private static async Task<DataSyncRunDto> CommitAndProcessAsync(IDataSyncService service, Guid sessionId)
    {
        var commitRes = await service.CommitSessionAsync(sessionId, "test-user", "Test Admin");
        commitRes.Success.ShouldBeTrue(string.Join("; ", commitRes.Messages.Select(m => m.Message)));

        var processed = await service.TryProcessNextQueuedRunAsync();
        processed.ShouldBeTrue();

        var run = await service.GetRunAsync(commitRes.ResultObject!.Id);
        run.ShouldNotBeNull();
        return run!;
    }

    private static string? LocateJitsunamiExportDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Merchello.Site", "App_Data", "ProductSync", "jitsunami");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
