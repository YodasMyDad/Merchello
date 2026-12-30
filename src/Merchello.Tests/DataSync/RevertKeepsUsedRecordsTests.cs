using Merchello.Core.BackInStock.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Reverting an import deletes only what the import created and nobody has used since.
/// </summary>
[Collection("Integration Tests")]
public class RevertKeepsUsedRecordsTests : IClassFixture<ServiceTestFixture>
{
    private const string ProductsCsv =
        "Handle,Title,Variant SKU,Variant Price,Variant Inventory Qty\nmug,Mug,MUG,12,5\ncup,Cup,CUP,8,7\n";

    private const string CustomersHeader = "Customer ID,First Name,Last Name,Email,Phone,Accepts Email Marketing,Tax Exempt,Tags,Note\n";
    private const string Imported = "501,Ann,Import,ann@example.com,,no,false,,From the file\n";
    private const string AlsoImported = "502,Bea,Import,bea@example.com,,no,false,,Also from a file\n";

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;
    private readonly IDataSyncService _service;

    public RevertKeepsUsedRecordsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
        _service = fixture.GetService<IDataSyncService>();
    }

    [Theory]
    [InlineData("order")]
    [InlineData("draft")]
    [InlineData("review")]
    [InlineData("back in stock")]
    public async Task AProductThatWasUsedSince_StaysWithItsStock_AndTheResultSaysSo(string use)
    {
        var run = await ImportProductsAsync();
        await UseAsync("MUG", use);

        var revert = await RevertAsync(run);

        await using var db = _fixture.CreateDbContext();
        var kept = await db.Products.AsNoTracking().Include(p => p.ProductWarehouses).ToListAsync();
        kept.ShouldHaveSingleItem().Sku.ShouldBe("MUG");
        kept[0].ProductWarehouses.ShouldHaveSingleItem().Stock.ShouldBe(5);
        (await db.LineItems.CountAsync() + await db.DraftOrderLineItems.CountAsync() + await db.ProductReviews.CountAsync() +
         await db.BackInStockSubscriptions.CountAsync()).ShouldBe(1);
        revert.Summary!.RevertedRecordCount.ShouldBe(1);
        revert.StageMessage!.ShouldContain("Reverted 1 record(s); 1 could not be reverted: 1 imported product(s) with orders, reviews");
        revert.StageMessage!.ShouldContain("Archived");
    }

    [Fact]
    public async Task ProductsThatNobodyUsed_AreDeleted_AlsoWhenSomeoneOnceAskedForThem()
    {
        var run = await ImportProductsAsync();
        await UseAsync("MUG", "unsubscribed");

        var revert = await RevertAsync(run);

        await using var db = _fixture.CreateDbContext();
        (await db.RootProducts.CountAsync()).ShouldBe(0);
        revert.StageMessage!.ShouldNotContain("could not be reverted");
    }

    [Fact]
    public async Task ACustomerThatExistedBefore_Stays_AfterAnImportedOneWasMergedIntoIt()
    {
        var kept = await AddCustomerAsync("Known for years");
        var run = await _runner.ImportAsync(DataSyncEntityType.Customers, CustomersHeader + Imported);
        await MergeAsync("ann@example.com", kept.Email);

        var revert = await RevertAsync(run);

        await AssertKeptAsync(kept, revert);
    }

    /// <summary>
    /// Merges by an earlier version left the record of the import as "created".
    /// </summary>
    [Fact]
    public async Task ACustomerThatExistedBefore_Stays_AfterAMergeByAnEarlierVersion()
    {
        var kept = await AddCustomerAsync("Known for years");
        var run = await _runner.ImportAsync(DataSyncEntityType.Customers, CustomersHeader + Imported);
        await MergeAsync("ann@example.com", kept.Email);
        await using (var db = _fixture.CreateDbContext())
        {
            await db.DataSyncRunRecords.Where(r => r.EntityKind == "Customer")
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Action, DataSyncRecordAction.Created));
        }

        var revert = await RevertAsync(run);

        await AssertKeptAsync(kept, revert);
    }

    [Fact]
    public async Task AnImportedCustomer_Stays_AfterAnotherOneWasMergedIntoIt()
    {
        var existing = await AddCustomerAsync("Known for years");
        var run = await _runner.ImportAsync(DataSyncEntityType.Customers, CustomersHeader + Imported);
        var imported = await FindAsync("ann@example.com");
        await MergeAsync(existing.Email, imported!.Email);

        var revert = await RevertAsync(run);

        await AssertKeptAsync(imported, revert);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACustomerMergedFromTwoOfTheSameImport_IsDeleted(bool isThirdMerged)
    {
        var run = await _runner.ImportAsync(
            DataSyncEntityType.Customers,
            CustomersHeader + Imported + AlsoImported + (isThirdMerged ? "503,Cat,Import,cat@example.com,,no,false,,\n" : ""));
        if (isThirdMerged)
        {
            await MergeAsync("cat@example.com", "ann@example.com");
        }

        await MergeAsync("ann@example.com", "bea@example.com");

        var revert = await RevertAsync(run);

        await using var db = _fixture.CreateDbContext();
        (await db.Customers.CountAsync()).ShouldBe(0);
        revert.StageMessage!.ShouldBe("Reverted 1 record(s).");
    }

    [Fact]
    public async Task ACustomerOfAnotherImport_Stays_WhenTheFirstImportIsReverted()
    {
        var first = await _runner.ImportAsync(DataSyncEntityType.Customers, CustomersHeader + Imported);
        await _runner.ImportAsync(DataSyncEntityType.Customers, CustomersHeader + AlsoImported);
        await MergeAsync("ann@example.com", "bea@example.com");

        var revert = await RevertAsync(first);

        await AssertKeptAsync((await FindAsync("bea@example.com"))!, revert);
    }

    private async Task AssertKeptAsync(Customer customer, DataSyncRunDto revert)
    {
        var now = await FindAsync(customer.Email);
        now.ShouldNotBeNull();
        now.Id.ShouldBe(customer.Id);
        now.Notes.ShouldNotBeNull().ShouldContain(customer.Notes!);
        revert.Summary!.RevertedRecordCount.ShouldBe(0);
        revert.StageMessage!.ShouldContain("1 could not be reverted: 1 ");
        revert.StageMessage!.ShouldContain("customer");
    }

    private async Task<DataSyncRunDto> ImportProductsAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        await builder.SaveChangesAsync();
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, ProductsCsv, o => o.DefaultWarehouseId = warehouse.Id);
        run.ItemsCreated.ShouldBe(2);
        return run;
    }

    private async Task UseAsync(string sku, string use)
    {
        await using var db = _fixture.CreateDbContext();
        var product = await db.Products.SingleAsync(p => p.Sku == sku);
        switch (use)
        {
            case "order":
                var builder = _fixture.CreateDataBuilder();
                var line = builder.CreateLineItem(builder.CreateOrder(), name: "Mug");
                line.ProductId = product.Id;
                await builder.SaveChangesAsync();
                _fixture.DbContext.ChangeTracker.Clear();
                return;
            case "draft":
                db.DraftOrders.Add(new DraftOrder
                {
                    DraftNumber = "D-1",
                    LineItems = [new DraftOrderLineItem { ProductId = product.Id, Name = "Mug", Sku = sku, Quantity = 1 }]
                });
                break;
            case "review":
                db.ProductReviews.Add(new ProductReview { ProductRootId = product.ProductRootId, AuthorName = "Rita", Body = "Good", Rating = 5 });
                break;
            default:
                db.BackInStockSubscriptions.Add(new BackInStockSubscription
                {
                    ProductRootId = product.ProductRootId,
                    ProductId = product.Id,
                    Email = "wait@example.com",
                    NormalizedEmail = "wait@example.com",
                    Status = use == "unsubscribed" ? BackInStockSubscriptionStatus.Unsubscribed : BackInStockSubscriptionStatus.Active
                });
                break;
        }

        await db.SaveChangesAsync();
    }

    private async Task<Customer> AddCustomerAsync(string notes)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("known@example.com", "Kim", "Known");
        customer.Notes = notes;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return customer;
    }

    private async Task MergeAsync(string sourceEmail, string targetEmail)
    {
        var merged = await _fixture.GetService<ICustomerMergeService>().MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = (await FindAsync(sourceEmail))!.Id,
            TargetCustomerId = (await FindAsync(targetEmail))!.Id,
            ActorUserName = "admin"
        });
        merged.Success.ShouldBeTrue(string.Join("; ", merged.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<DataSyncRunDto> RevertAsync(DataSyncRunDto run)
    {
        var revert = await _service.RevertRunAsync(run.Id);
        revert.Success.ShouldBeTrue(string.Join("; ", revert.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return revert.ResultObject!;
    }

    private async Task<Customer?> FindAsync(string email)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Email == email);
    }
}
