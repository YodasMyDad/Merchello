using Merchello.Core.DataSync.Models;
using Merchello.Tests.SqlServer;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>On SQL Server, an import of reviews can lose a deadlock to the deletion of a product.</summary>
[Collection("Integration Tests")]
public class ReviewImportDeadlockTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string Header = "product_handle,rating,body,reviewer_name,reviewer_email,external_review_id\n";

    [Theory]
    [InlineData("INSERT INTO")]
    [InlineData("UPDATE")]
    public async Task ABatchThatLosesADeadlock_IsSavedAgain_AndCountsOnce(string command)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var data = fixture.CreateDataBuilder();
        data.CreateProductRoot("Boot").RootUrl = "boot";
        data.CreateCustomer("sam@example.com");
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        await SqlServerReviewImportTests.ImportAsync(fixture, $"{Header}boot,4,First,Sam,sam@example.com,r1\n");
        var deadlock = new DeadlockOnce("merchelloProductReviews", command);

        // One change, one new review, the same one again with other words, and a second review of the same customer
        var run = await SqlServerReviewImportTests.ImportAsync(
            fixture,
            $"{Header}boot,5,Changed,Sam,sam@example.com,r1\nboot,5,New,Kim,kim@example.com,r2\nboot,1,Other,Kim,kim@example.com,r2\nboot,3,Second,Sam,sam@example.com,r3\n",
            deadlock);

        deadlock.Count.ShouldBe(1);
        run.Status.ShouldNotBe(DataSyncRunStatus.Failed, run.ErrorMessage);
        (run.ItemsCreated, run.ItemsUpdated, run.ItemsSkipped).ShouldBe((1, 1, 2));
        await using var db = fixture.CreateDbContext();
        (await db.ProductReviews.AsNoTracking().OrderBy(r => r.Body).Select(r => r.Body).ToListAsync()).ShouldBe(["Changed", "New"]);
        (await db.DataSyncRunRecords.CountAsync(r => r.RunId == run.Id)).ShouldBe(2);
        (await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == run.Id).OrderBy(i => i.Code).Select(i => i.Code).ToListAsync())
            .ShouldBe(["duplicate_customer_review", "review_repeated"]);
    }
}
