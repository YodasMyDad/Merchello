using System.Text;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// On SQL Server the shop can save a review while an import is about to save one of the same customer and product.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerReviewImportTests(SqlServerFixture fixture)
{
    private const string Email = "buyer@example.com";
    private const string Header = "product_handle,rating,body,reviewer_name,reviewer_email,external_review_id\n";

    [SqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewOfTheShopThatIsSavedJustBefore_Stays_AndTheOtherRowsAreImported(bool isUpdate)
    {
        var services = fixture.ResetServices();
        var builder = services.CreateDataBuilder();
        var boot = builder.CreateProductRoot("Boot");
        boot.RootUrl = "boot";
        builder.CreateProductRoot("Cap").RootUrl = "cap";
        var customer = builder.CreateCustomer(Email);
        await builder.SaveChangesAsync();
        if (isUpdate)
        {
            // The row then moves this review to the product that the customer reviews in the shop
            (await ImportAsync(services, $"{Header}cap,5,First,Sam,{Email},r1\n")).ItemsCreated.ShouldBe(1);
        }

        var run = await ImportAsync(
            services,
            $"{Header}boot,4,Imported,Sam,{Email},r1\nboot,5,Other,Kim,kim@example.com,r2\n",
            new BeforeReviewsAreSaved(async () =>
            {
                await using var shop = services.CreateDbContext();
                shop.ProductReviews.Add(new ProductReview
                {
                    ProductRootId = boot.Id, CustomerId = customer.Id, AuthorName = "Sam", Rating = 3, Body = "From the shop", SourceProvider = "merchello"
                });
                await shop.SaveChangesAsync();
            }));

        run.Status.ShouldNotBe(DataSyncRunStatus.Failed, run.ErrorMessage);
        (run.ItemsCreated, run.ItemsUpdated, run.ItemsSkipped).ShouldBe((1, 0, 1));
        await using var db = services.CreateDbContext();
        (await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.RunId == run.Id)).Code.ShouldBe("duplicate_customer_review");
        (await db.DataSyncRunRecords.AsNoTracking().CountAsync(r => r.RunId == run.Id)).ShouldBe(1);
        var bodies = await db.ProductReviews.AsNoTracking().OrderBy(r => r.Body).Select(r => r.Body).ToListAsync();
        bodies.ShouldBe(isUpdate ? ["First", "From the shop", "Other"] : ["From the shop", "Other"]);
    }

    [SqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductThatIsDeletedWhileItsReviewIsSaved_WaitsForTheImport(bool isUpdate)
    {
        var services = fixture.ResetServices();
        var builder = services.CreateDataBuilder();
        var boot = builder.CreateProductRoot("Boot");
        boot.RootUrl = "boot";
        builder.CreateProduct("Boot", boot);
        builder.CreateCustomer(Email);
        await builder.SaveChangesAsync();
        if (isUpdate)
        {
            (await ImportAsync(services, $"{Header}boot,4,First,Sam,{Email},r1\n")).ItemsCreated.ShouldBe(1);
        }

        Task<CrudResult<bool>>? deletion = null;
        var run = await ImportAsync(
            services,
            $"{Header}boot,5,Changed,Sam,{Email},r1\n",
            new BeforeReviewsAreSaved(async () =>
            {
                deletion = Together.StartRequest(async () =>
                {
                    using var scope = services.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IProductService>().DeleteProductRoot(boot.Id);
                });
                // Without the import's lock it is done well within this time
                await Task.WhenAny(deletion, Task.Delay(TimeSpan.FromSeconds(2)));
            }));

        run.Status.ShouldNotBe(DataSyncRunStatus.Failed, run.ErrorMessage);
        (run.ItemsCreated + run.ItemsUpdated, run.ItemsSkipped).ShouldBe((1, 0));
        (await deletion.ShouldNotBeNull()).Success.ShouldBeTrue();
        await using var db = services.CreateDbContext();
        (await db.RootProducts.CountAsync()).ShouldBe(0);
        (await db.ProductReviews.CountAsync()).ShouldBe(0);
    }

    internal static async Task<DataSyncRun> ImportAsync(ServiceTestFixture services, string csv, params IInterceptor[] interceptors)
    {
        using var scope = services.CreateScope();
        var processor = ActivatorUtilities.CreateInstance<ReviewDataSyncProcessor>(
            scope.ServiceProvider, InterceptedScopeProviderFactory.Create(services, interceptors));
        var server = DataSyncTestServices.CreateServer(services, processor);
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var session = await server.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream, FileName = "reviews.csv", EntityType = DataSyncEntityType.Reviews
        });
        session.Success.ShouldBeTrue(string.Join("; ", session.Messages.Select(m => m.Message)));
        var commit = await server.CommitSessionAsync(session.ResultObject!.Id, "user", "User");
        commit.Success.ShouldBeTrue(string.Join("; ", commit.Messages.Select(m => m.Message)));
        (await server.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        await using var db = services.CreateDbContext();
        return await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == commit.ResultObject!.Id);
    }

    private sealed class BeforeReviewsAreSaved(Func<Task> action) : SaveChangesInterceptor
    {
        private bool _hasRun;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_hasRun && eventData.Context!.ChangeTracker.Entries<ProductReview>().Any())
            {
                _hasRun = true;
                await action();
            }

            return result;
        }
    }
}
