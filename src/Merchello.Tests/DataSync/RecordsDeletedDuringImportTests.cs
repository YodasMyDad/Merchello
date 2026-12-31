using System.Text;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// A long import reads the products, customers and orders once. When somebody deletes one before its batch is saved, the import must
/// not point to it: the database refuses that, and the whole import would fail.
/// </summary>
[Collection("Integration Tests")]
public class RecordsDeletedDuringImportTests : IClassFixture<ServiceTestFixture>
{
    // More than one batch of 50
    private const int Rows = 60;
    private const string Email = "leaving@example.com";

    private readonly ServiceTestFixture _fixture;

    public RecordsDeletedDuringImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task OrdersOfACustomerDeletedMeanwhile_AreImported_WithANewCustomer()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        var customer = builder.CreateCustomer(Email);
        await builder.SaveChangesAsync();
        var csv = new StringBuilder("Name,Email,Financial Status,Fulfillment Status,Currency,Total,Lineitem quantity,Lineitem name,Lineitem price\n");
        for (var i = 1; i <= Rows; i++)
        {
            csv.Append($"#{i},{(i > 50 ? Email : $"buyer{i}@example.com")},paid,unfulfilled,GBP,10,1,Boot,10\n");
        }

        var run = await ImportAsync(DataSyncEntityType.Orders, csv.ToString(), db => db.Customers.Where(c => c.Id == customer.Id).ExecuteDeleteAsync());

        run.Status.ShouldBe(DataSyncRunStatus.Completed, run.ErrorMessage);
        run.ItemsCreated.ShouldBe(Rows);
        await using var db = _fixture.CreateDbContext();
        var newCustomer = await db.Customers.AsNoTracking().SingleAsync(c => c.Email == Email);
        newCustomer.Id.ShouldNotBe(customer.Id);
        (await db.Invoices.CountAsync(i => i.CustomerId == newCustomer.Id)).ShouldBe(10);
    }

    [Fact]
    public async Task ReviewsOfACustomerDeletedMeanwhile_AreImported_WithoutTheCustomer()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateProductRoot("Boot").RootUrl = "boot";
        var customer = builder.CreateCustomer(Email);
        await builder.SaveChangesAsync();
        var csv = new StringBuilder("product_handle,rating,body,reviewer_name,reviewer_email,external_review_id\n");
        for (var i = 1; i <= Rows; i++)
        {
            csv.Append($"boot,5,Text {i},Sam,{(i == Rows ? Email : $"buyer{i}@example.com")},r{i}\n");
        }

        var run = await ImportAsync(DataSyncEntityType.Reviews, csv.ToString(), db => db.Customers.Where(c => c.Id == customer.Id).ExecuteDeleteAsync());

        run.Status.ShouldBe(DataSyncRunStatus.Completed, run.ErrorMessage);
        run.ItemsCreated.ShouldBe(Rows);
        await using var db = _fixture.CreateDbContext();
        (await db.ProductReviews.AsNoTracking().SingleAsync(r => r.ExternalReviewId == $"r{Rows}")).CustomerId.ShouldBeNull();
    }

    [Fact]
    public async Task ReviewsOfAProductDeletedMeanwhile_AreReported_AndTheOthersAreImported()
    {
        var leaving = await SeedBootAndCapAsync();
        var csv = new StringBuilder("product_handle,rating,body,reviewer_name,reviewer_email,external_review_id\n");
        for (var i = 1; i <= Rows; i++)
        {
            csv.Append($"{(i == Rows ? "cap" : "boot")},5,Text {i},Sam,buyer{i}@example.com,r{i}\n");
        }

        var run = await ImportAsync(DataSyncEntityType.Reviews, csv.ToString(), db => db.RootProducts.Where(r => r.Id == leaving).ExecuteDeleteAsync());

        run.Status.ShouldNotBe(DataSyncRunStatus.Failed, run.ErrorMessage);
        (run.ItemsCreated, run.ItemsSkipped).ShouldBe((Rows - 1, 1));
        await using var db = _fixture.CreateDbContext();
        (await db.ProductReviews.CountAsync()).ShouldBe(Rows - 1);
        var issue = await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.RunId == run.Id);
        (issue.Code, issue.RowNumber).ShouldBe(("unmatched_review_product", Rows + 1));
    }

    /// <summary>
    /// Row 60 moves a review to a product that is deleted, and row 59 changes a review that is deleted.
    /// </summary>
    [Fact]
    public async Task EditedReviews_WhoseProductOrReviewIsDeletedMeanwhile_AreReported()
    {
        var leaving = await SeedBootAndCapAsync();
        string Csv(int rating, string lastHandle) =>
            "product_handle,rating,body,reviewer_name,external_review_id\n" +
            string.Concat(Enumerable.Range(1, Rows).Select(i => $"{(i == Rows ? lastHandle : "boot")},{rating},Text {i},Sam {i},r{i}\n"));
        (await ImportAsync(DataSyncEntityType.Reviews, Csv(5, "boot"), _ => Task.CompletedTask)).ItemsCreated.ShouldBe(Rows);

        var run = await ImportAsync(DataSyncEntityType.Reviews, Csv(4, "cap"), async db =>
        {
            await db.RootProducts.Where(r => r.Id == leaving).ExecuteDeleteAsync();
            await db.ProductReviews.Where(r => r.ExternalReviewId == "r59").ExecuteDeleteAsync();
        });

        run.Status.ShouldNotBe(DataSyncRunStatus.Failed, run.ErrorMessage);
        await using var db = _fixture.CreateDbContext();
        (await db.ProductReviews.AsNoTracking().Select(r => r.Rating).ToListAsync()).ShouldAllBe(rating => rating == 4);
        (await db.ProductReviews.AsNoTracking().Include(r => r.ProductRoot).SingleAsync(r => r.ExternalReviewId == "r60")).ProductRoot!.RootName.ShouldBe("Boot");
        (await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == run.Id).ToListAsync())
            .ShouldContain(i => i.Code == "unmatched_review_product" && i.RowNumber == Rows + 1);
    }

    /// <summary>
    /// A line keeps the ID of a deleted product, as the lines of every order do. The database has no foreign key for it.
    /// </summary>
    [Fact]
    public async Task OrdersOfAProductDeletedMeanwhile_AreImported()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        var leaving = builder.CreateProductRoot("Cap");
        builder.CreateProduct("Cap", leaving, 10m).Sku = "CAP";
        await builder.SaveChangesAsync();
        var csv = new StringBuilder("Name,Email,Financial Status,Fulfillment Status,Currency,Total,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku\n");
        for (var i = 1; i <= Rows; i++)
        {
            csv.Append($"#{i},buyer{i}@example.com,paid,unfulfilled,GBP,10,1,Cap,10,CAP\n");
        }

        var run = await ImportAsync(DataSyncEntityType.Orders, csv.ToString(), async db =>
        {
            await db.Products.Where(p => p.ProductRootId == leaving.Id).ExecuteDeleteAsync();
            await db.RootProducts.Where(r => r.Id == leaving.Id).ExecuteDeleteAsync();
        });

        run.Status.ShouldBe(DataSyncRunStatus.Completed, run.ErrorMessage);
        run.ItemsCreated.ShouldBe(Rows);
        await using var db = _fixture.CreateDbContext();
        (await db.LineItems.AsNoTracking().CountAsync(l => l.Sku == "CAP" && l.Amount == 10m && l.Quantity == 1)).ShouldBe(Rows);
    }

    private async Task<Guid> SeedBootAndCapAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateProductRoot("Boot").RootUrl = "boot";
        var cap = builder.CreateProductRoot("Cap");
        cap.RootUrl = "cap";
        await builder.SaveChangesAsync();
        return cap.Id;
    }

    private async Task<DataSyncRun> ImportAsync(
        DataSyncEntityType type, string csv, Func<Merchello.Core.Data.MerchelloDbContext, Task> delete)
    {
        using var scope = _fixture.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<IEnumerable<IDataSyncEntityProcessor>>().Single(p => p.EntityType == type);
        var hasDeleted = false;
        var server = DataSyncTestServices.CreateServer(_fixture, new HookedDataSyncProcessor(processor, async () =>
        {
            await using var db = _fixture.CreateDbContext();
            await delete(db);
            hasDeleted = true;
        }));
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var session = await server.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = "import.csv",
            EntityType = type
        });
        session.Success.ShouldBeTrue(string.Join("; ", session.Messages.Select(m => m.Message)));
        var commit = await server.CommitSessionAsync(session.ResultObject!.Id, "user", "User");
        commit.Success.ShouldBeTrue(string.Join("; ", commit.Messages.Select(m => m.Message)));

        (await server.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

        hasDeleted.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == commit.ResultObject!.Id);
    }
}
