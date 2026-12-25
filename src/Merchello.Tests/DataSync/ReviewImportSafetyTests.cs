using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class ReviewImportSafetyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public ReviewImportSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task ExportThenImport_ChangesNothing(DataSyncUpdateMode mode)
    {
        await SeedReviewsAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var csv = await _runner.ExportAsync(DataSyncEntityType.Reviews);
        var preview = await _runner.PreviewAsync(DataSyncEntityType.Reviews, csv, o => o.UpdateMode = mode);
        var run = await _runner.ImportAsync(DataSyncEntityType.Reviews, csv, o => o.UpdateMode = mode);

        preview.DryRunPreview!.WillCreateCount.ShouldBe(0);
        preview.DryRunPreview.WillUpdateCount.ShouldBe(6);
        preview.Validation!.Issues.ShouldBeEmpty();
        run.ItemsCreated.ShouldBe(0);
        run.ItemsUpdated.ShouldBe(6);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task EditingOneCellOfOurExport_ChangesOnlyThatField()
    {
        var reviews = await SeedReviewsAsync();
        var target = reviews[1];
        var csv = (await _runner.ExportAsync(DataSyncEntityType.Reviews)).Replace("Pending body", "Edited body");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);

        var differences = before.DifferencesTo(await DatabaseSnapshot.CaptureAsync(_fixture));
        differences.Count.ShouldBe(2, string.Join("\n", differences));
        differences.ShouldContain(d => d.Contains(".Body: Pending body -> Edited body"));
        differences.ShouldContain(d => d.Contains(".DateUpdatedUtc:"));
        (await ReviewAsync(target.Id)).Status.ShouldBe(ReviewStatus.Pending);
    }

    [Fact]
    public async Task AMissingColumn_NeverPublishesOrClearsAnything()
    {
        var reviews = await SeedReviewsAsync();
        var hidden = reviews[2];

        foreach (var mode in new[] { DataSyncUpdateMode.CreateAndUpdate, DataSyncUpdateMode.PatchNonEmpty })
        {
            await _runner.ImportAsync(DataSyncEntityType.Reviews,
                $"product_handle,rating,body,reviewer_name,external_review_id\n,5,New words,,{hidden.Id:N}\n", o => o.UpdateMode = mode);

            var after = await ReviewAsync(hidden.Id);
            after.ShouldSatisfyAllConditions(
                r => r.Body.ShouldBe("New words"),
                r => r.Rating.ShouldBe(5),
                r => r.Status.ShouldBe(ReviewStatus.Rejected),
                r => r.Title.ShouldBe("Hidden title"),
                r => r.AuthorName.ShouldBe("Hidden author"),
                r => r.MerchantReply.ShouldBe("Sorry"),
                r => r.PhotosJson.ShouldBe(hidden.PhotosJson),
                r => r.DateReviewedUtc.ShouldBe(hidden.DateReviewedUtc));
        }
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, true, null)]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, false, "Hidden title")]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, true, "Hidden title")]
    public async Task ABlankCell_ClearsOnlyInFullMode_AfterConfirmation(DataSyncUpdateMode mode, bool isConfirmed, string? expectedTitle)
    {
        var hidden = (await SeedReviewsAsync())[2];
        var csv = $"product_handle,rating,title,body,reviewer_name,external_review_id\n,4,,,,{hidden.Id:N}\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Reviews, csv, o => o.UpdateMode = mode);
        DataSyncTestRunner.ValuesToClear(preview).ShouldBe(mode == DataSyncUpdateMode.PatchNonEmpty ? "" : "title (1)");
        await _runner.ImportAsync(DataSyncEntityType.Reviews, csv, o => o.UpdateMode = mode, clearBlankValues: isConfirmed);

        var after = await ReviewAsync(hidden.Id);
        after.Title.ShouldBe(expectedTitle);
        after.Body.ShouldBe("Hidden body");
        after.AuthorName.ShouldBe("Hidden author");
        after.Rating.ShouldBe(4);
    }

    [Fact]
    public async Task PatchMode_UpdatesFilledCells()
    {
        var pending = (await SeedReviewsAsync())[1];

        await _runner.ImportAsync(DataSyncEntityType.Reviews,
            $"product_handle,rating,title,body,reviewer_name,status,external_review_id\n,3,New title,New body,New author,Published,{pending.Id:N}\n",
            o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        var after = await ReviewAsync(pending.Id);
        (after.Title, after.Body, after.AuthorName, after.Status).ShouldBe(("New title", "New body", "New author", ReviewStatus.Approved));
    }

    [Fact]
    public async Task TheReviewOfAnErasedCustomer_IsNotFilledInAgain()
    {
        var review = (await SeedReviewsAsync())[0];
        var csv = await _runner.ExportAsync(DataSyncEntityType.Reviews);
        await using (var db = _fixture.CreateDbContext())
        {
            var tracked = await db.ProductReviews.SingleAsync(r => r.Id == review.Id);
            tracked.IsAnonymized = true;
            tracked.AuthorName = "Anonymous";
            tracked.AuthorEmail = null;
            tracked.Body = "[removed]";
            await db.SaveChangesAsync();
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ThirdPartyReviewsWithoutDateOrId_AreNotDuplicatedByASecondImport()
    {
        await SeedReviewsAsync();
        const string csv = "product_handle,rating,body,reviewer_name\nshop/red-boot,5,Love it,Kim\n";

        (await _runner.ImportAsync(DataSyncEntityType.Reviews, csv)).ItemsCreated.ShouldBe(1);
        (await _runner.ImportAsync(DataSyncEntityType.Reviews, csv)).ShouldSatisfyAllConditions(
            r => r.ItemsCreated.ShouldBe(0),
            r => r.ItemsUpdated.ShouldBe(1));
    }

    /// <summary>
    /// One person wrote the same text twice, so only the title tells the reviews apart.
    /// </summary>
    [Fact]
    public async Task TheSameTextTwice_TheTitleTellsWhichReviewIsMeant()
    {
        var product = (await SeedReviewsAsync())[0].ProductRootId;
        var factory = new ReviewFactory();
        var when = new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        List<ProductReview> twins = [.. new[] { "First", "Second", "Third" }.Select(t =>
            factory.CreateReview(product, "Kim", 5, "Love it", title: t, status: ReviewStatus.Approved, dateReviewedUtc: when))];
        await using (var db = _fixture.CreateDbContext())
        {
            db.ProductReviews.AddRange(twins);
            await db.SaveChangesAsync();
        }

        foreach (var twin in twins)
        {
            await _runner.ImportAsync(DataSyncEntityType.Reviews,
                $"product_handle,rating,title,body,reviewer_name,location\nshop/red-boot,5,{twin.Title},Love it,Kim,In {twin.Title}\n");
        }

        foreach (var twin in twins)
        {
            var after = await ReviewAsync(twin.Id);
            (after.Title, after.ReviewerLocation).ShouldBe((twin.Title, $"In {twin.Title}"));
        }
    }

    private async Task<ProductReview> ReviewAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductReviews.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task OurExportWithoutReviewIds_UpdatesTheReviews_InsteadOfAddingThemAgain(DataSyncUpdateMode mode)
    {
        var reviews = await SeedReviewsAsync();
        var csv = CsvTestEditor.WithoutColumns(await _runner.ExportAsync(DataSyncEntityType.Reviews), "external_review_id")
            .Replace("Hidden title", "New title");

        var run = await _runner.ImportAsync(DataSyncEntityType.Reviews, csv, o => o.UpdateMode = mode);

        run.ItemsCreated.ShouldBe(0);
        await using var db = _fixture.CreateDbContext();
        (await db.ProductReviews.CountAsync()).ShouldBe(reviews.Count);
        (await db.ProductReviews.AsNoTracking().SingleAsync(r => r.Id == reviews[2].Id)).Title.ShouldBe("New title");
    }

    /// <summary>
    /// The review ID and other cells that say which review it is were emptied. The row is matched by what is left, or it is an error.
    /// </summary>
    [Theory]
    [InlineData("body")]
    [InlineData("body", "title")]
    [InlineData("body", "review_date")]
    [InlineData("body", "review_date", "reviewer_name", "reviewer_email")]
    [InlineData("reviewer_name", "reviewer_email")]
    [InlineData("body", "review_date", "title")]
    [InlineData("body", "review_date", "title", "reviewer_name", "reviewer_email")]
    public async Task BlankingTheIdAndOtherCells_NeverAddsAReview(params string[] columns)
    {
        await SeedReviewsAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Reviews);
        foreach (var column in columns.Append("external_review_id").OrderBy(c => c == "body"))
        {
            csv = CsvTestEditor.Edit(csv, "body", "Hidden body", column, "");
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Reviews, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);

        (preview.DryRunPreview!.WillCreateCount, run.ItemsCreated, run.ErrorCount).ShouldBe((0, 0, 0));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    /// <summary>
    /// The title was edited and the other cells were emptied, so the row can be a new review or one that exists.
    /// </summary>
    [Fact]
    public async Task ARowThatMayBeAnExistingReview_IsAnError()
    {
        await SeedReviewsAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Reviews);
        csv = CsvTestEditor.Edit(csv, "body", "Hidden body", "title", "Another title");
        foreach (var column in new[] { "external_review_id", "review_date", "body" })
        {
            csv = CsvTestEditor.Edit(csv, "title", "Another title", column, "");
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Reviews, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);

        preview.DryRunPreview!.Warnings.Count(w => w.Contains("has no review ID")).ShouldBe(1);
        (preview.DryRunPreview.WillCreateCount, run.ItemsCreated, run.ErrorCount).ShouldBe((0, 0, 1));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ARowThatFitsTwoEqualReviews_IsAnError()
    {
        var product = (await SeedReviewsAsync())[0].ProductRootId;
        var when = new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = _fixture.CreateDbContext())
        {
            db.ProductReviews.AddRange(Enumerable.Range(0, 2).Select(_ =>
                new ReviewFactory().CreateReview(product, "Kim", 5, "Love it", status: ReviewStatus.Approved, dateReviewedUtc: when)));
            await db.SaveChangesAsync();
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var run = await _runner.ImportAsync(DataSyncEntityType.Reviews, "product_handle,rating,body,reviewer_name,location\nshop/red-boot,5,Love it,Kim,Leeds\n");

        (run.ItemsCreated, run.ItemsUpdated, run.ErrorCount).ShouldBe((0, 0, 1));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ASecondReviewOfOneProductByOneCustomer_IsReported_AndTheOtherRowsAreImported()
    {
        await SeedReviewsAsync();
        const string csv =
            "product_handle,rating,body,reviewer_name,reviewer_email,external_review_id\n" +
            "shop/red-boot,5,Again,Anna,buyer@example.com,x1\n" +
            "shop/red-boot,4,Someone else,Kim,kim@example.com,x2\n";

        var run = await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);

        run.Status.ShouldBe(DataSyncRunStatus.CompletedWithErrors, run.ErrorMessage);
        (run.ItemsCreated, run.ItemsSkipped).ShouldBe((1, 1));
        await using var db = _fixture.CreateDbContext();
        var issue = await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.RunId == run.Id && i.Code == "duplicate_customer_review");
        issue.Message.ShouldBe("Row 2: this customer already has a review of this product, so the row was not imported. A customer can review a product once.");
        (await db.ProductReviews.AnyAsync(r => r.ExternalReviewId == "x2")).ShouldBeTrue();

        (await _runner.ImportAsync(DataSyncEntityType.Reviews, csv)).ItemsCreated.ShouldBe(0);
    }

    [Fact]
    public async Task TwoReviewsOfOneProductByOneCustomerInTheFile_TheFirstIsImported()
    {
        await SeedReviewsAsync();
        var builder = _fixture.CreateDataBuilder();
        builder.CreateCustomer("new@example.com");
        await builder.SaveChangesAsync();

        var run = await _runner.ImportAsync(DataSyncEntityType.Reviews,
            "product_handle,rating,body,reviewer_name,reviewer_email,external_review_id\n" +
            "shop/red-boot,5,One,Sam,new@example.com,y1\nshop/red-boot,1,Two,Sam,new@example.com,y2\n");

        run.Status.ShouldBe(DataSyncRunStatus.CompletedWithErrors, run.ErrorMessage);
        await using var db = _fixture.CreateDbContext();
        (await db.ProductReviews.AsNoTracking().Where(r => r.AuthorName == "Sam").ToListAsync()).ShouldHaveSingleItem().Body.ShouldBe("One");
    }

    [Fact]
    public async Task RowsWithTheSameNewId_AreOneReview()
    {
        await SeedReviewsAsync();
        const string csv =
            "product_handle,rating,title,body,reviewer_name,reply,external_review_id\n" +
            "shop/red-boot,5,,Fine,Kim,,y1\nshop/red-boot,2,A title,Fine,Kim,Thanks,y1\n";

        var run = await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);

        (run.ItemsCreated, run.ItemsSkipped).ShouldBe((1, 1));
        await using var db = _fixture.CreateDbContext();
        var review = await db.ProductReviews.AsNoTracking().SingleAsync(r => r.ExternalReviewId == "y1");
        (review.Rating, review.Title, review.MerchantReply).ShouldBe((5, "A title", "Thanks"));
        (await db.DataSyncIssues.AsNoTracking().SingleAsync(i => i.RunId == run.Id)).Message
            .ShouldBe("Rows 2, 3 are about the same review, so it was imported once. Where the rows are different, the first one was used.");

        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);
        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    /// <summary>
    /// Saving a part of the row would let the next import of the file save the rest.
    /// </summary>
    [Fact]
    public async Task ARowThatWouldGiveACustomerASecondReview_ChangesNothing()
    {
        var orphan = (await SeedReviewsAsync()).Single(r => r.AuthorName == "Orphan author");
        var csv = await _runner.ExportAsync(DataSyncEntityType.Reviews);
        foreach (var (column, value) in new[] { ("product_handle", "shop/red-boot"), ("reviewer_email", "buyer@example.com"), ("body", "Moved") })
        {
            csv = CsvTestEditor.Edit(csv, "external_review_id", orphan.Id.ToString("N"), column, value);
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        for (var i = 0; i < 2; i++)
        {
            var run = await _runner.ImportAsync(DataSyncEntityType.Reviews, csv);

            (run.ItemsUpdated, run.ItemsSkipped, run.WarningCount).ShouldBe((5, 1, 1));
            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        }
    }

    /// <summary>
    /// The import fills in the variant of the SKU and the date of a reply. Blank cells must not remove them the next time.
    /// </summary>
    [Fact]
    public async Task WhatTheFirstImportFilledIn_IsNotClearedByTheSecond()
    {
        await SeedReviewsAsync();
        string sku;
        await using (var db = _fixture.CreateDbContext())
        {
            sku = (await db.Products.AsNoTracking().FirstAsync(p => p.Name == "Red Boot 41")).Sku!;
        }

        var csv = "product_handle,product_sku,variant,rating,body,reviewer_name,reply,reply_date,external_review_id\n" +
                  $"shop/red-boot,{sku},,5,Fine,Kim,Thanks,,z1\n";
        await _runner.ImportAsync(DataSyncEntityType.Reviews, csv, clearBlankValues: true);
        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await using (var db = _fixture.CreateDbContext())
        {
            var review = await db.ProductReviews.AsNoTracking().SingleAsync(r => r.ExternalReviewId == "z1");
            review.VariantSummary.ShouldBe("Red Boot 41");
            review.MerchantReplyDateUtc.ShouldNotBeNull();
        }

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Reviews, csv);
        DataSyncTestRunner.Losses(preview).ShouldBeEmpty();
        await _runner.ImportAsync(DataSyncEntityType.Reviews, csv, clearBlankValues: true);

        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    internal async Task<List<ProductReview>> SeedReviewsAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("buyer@example.com");
        var root = builder.CreateProductRoot("Red Boot");
        root.RootUrl = "shop/red-boot";
        var first = builder.CreateProduct("Red Boot 40", root, 10m);
        var second = builder.CreateProduct("Red Boot 41", root, 10m, isDefault: false);
        var unnamed = builder.CreateProductRoot("No URL");
        unnamed.RootUrl = null;
        builder.CreateProduct("No URL", unnamed, 5m).Sku = null;

        // The buyer did buy the product, but this review was never marked as verified
        var warehouse = builder.CreateWarehouse("Main");
        var invoice = builder.CreateInvoice("buyer@example.com", 10m, customer);
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse));
        builder.CreateLineItem(order, first, name: "Red Boot 40", quantity: 1, amount: 10m);
        await builder.SaveChangesAsync();

        var factory = new ReviewFactory();
        var when = new DateTime(2025, 3, 30, 1, 30, 15, 987, DateTimeKind.Utc);
        List<ProductReview> reviews =
        [
            factory.CreateReview(root.Id, "=Anna, \"the\" buyer", 5, "Great,\nreally \"great\".\n\n+1", productId: second.Id,
                customerId: customer.Id, authorEmail: "Buyer@Example.com", reviewerLocation: "Zürich, CH", variantSummary: "41 / Red",
                title: "'90s look", status: ReviewStatus.Approved, dateReviewedUtc: when, merchantReply: "@Anna thanks", merchantReplyDateUtc: when.AddDays(1),
                photosJson: """[{"id":"a","url":"/media/reviews/one two.jpg","storageToken":"t1"},{"id":"b","url":"https://cdn.example.com/x,y.jpg"}]"""),
            factory.CreateReview(root.Id, "Pending author", 1, "Pending body", status: ReviewStatus.Pending, dateReviewedUtc: when),
            factory.CreateReview(root.Id, "Hidden author", 2, "Hidden body", title: "Hidden title", status: ReviewStatus.Rejected,
                dateReviewedUtc: when, merchantReply: "Sorry", photosJson: """[{"id":"c","url":"/api/reviews/photo/c","storageToken":"t2"}]"""),
            factory.CreateReview(root.Id, "Spam author", 3, "Spam body", status: ReviewStatus.Spam, dateReviewedUtc: when),
            factory.CreateReview(unnamed.Id, "Orphan author", 4, "Orphan body", status: ReviewStatus.Approved, isVerifiedBuyer: true, dateReviewedUtc: when),
            factory.CreateReview(root.Id, "Imported author", 4, "Imported body", status: ReviewStatus.Approved, externalReviewId: "judgeme-1", dateReviewedUtc: when)
        ];

        await using var db = _fixture.CreateDbContext();
        db.ProductReviews.AddRange(reviews);
        await db.SaveChangesAsync();
        return reviews;
    }
}
