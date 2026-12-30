using System.Text;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Reviews.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Reviews;

[Collection("Integration Tests")]
public class ReviewDataSyncTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReviewDataSyncTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public void ReviewsCsvSourceAdapter_AutoDetectsJudgeMeAndReviewsIoAndNeverMapsIpAddress()
    {
        var adapter = new ReviewsCsvSourceAdapter();

        string[] judgeMeHeaders =
        [
            "title", "body", "rating", "review_date", "reviewer_name", "reviewer_email",
            "product_id", "product_handle", "reply", "reply_date", "picture_urls",
            "ip_address", "location", "curated", "verified_buyer", "source", "id"
        ];

        adapter.CanDetect(judgeMeHeaders, out var jmEntity, out var jmConfidence).ShouldBeTrue();
        jmConfidence.ShouldBeGreaterThanOrEqualTo(0.8);
        jmEntity.ShouldBe(DataSyncEntityType.Reviews);

        var mappings = adapter.SuggestMappings(DataSyncEntityType.Reviews, judgeMeHeaders, []);
        mappings.Single(m => m.SourceHeader == "product_handle").TargetField.ShouldBe("ProductHandle");
        mappings.Single(m => m.SourceHeader == "picture_urls").TargetField.ShouldBe("PictureUrls");
        mappings.Single(m => m.SourceHeader == "curated").TargetField.ShouldBe("Curated");
        // GDPR: ip_address MUST NEVER be mapped or imported
        mappings.Single(m => m.SourceHeader == "ip_address").TargetField.ShouldBeNull();

        string[] reviewsIoHeaders =
        [
            "sku", "rating", "review", "date_created", "reviewer_name", "reviewer_email", "verified_buyer", "reply"
        ];
        adapter.CanDetect(reviewsIoHeaders, out var rioEntity, out var rioConfidence).ShouldBeTrue();
        rioConfidence.ShouldBeGreaterThanOrEqualTo(0.6);
        rioEntity.ShouldBe(DataSyncEntityType.Reviews);
    }

    [Fact]
    public async Task JudgeMeCsvImport_LinksProductsCrossMatchesVerifiedQuarantinesSpamLocalizesPhotosExportsAndReverts()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Jitsunami Heritage Gi", taxGroup);
        productRoot.RootUrl = "products/jitsunami-heritage-gi";
        var variant = dataBuilder.CreateProduct("Jitsunami Heritage Gi - A2", productRoot, 140m);
        variant.Sku = "JITS-GI-A2";

        var customer = dataBuilder.CreateCustomer("verified@example.com", "Marcus", "Almeida");
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, 0m);
        var invoice = dataBuilder.CreateInvoice("verified@example.com", 140m, customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        dataBuilder.CreateLineItem(order, variant, name: "Jitsunami Heritage Gi - A2", quantity: 1, amount: 140m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // 1. Downloadable template CSV returns canonical reviews template
        var (templateBytes, templateName) = await dataSyncService.GenerateTemplateCsvAsync(DataSyncEntityType.Reviews);
        templateName.ShouldBe("merchello-reviews-template.csv");
        Encoding.UTF8.GetString(templateBytes).ShouldContain("product_handle");

        // 2. Import Judge.me 2026 17-column CSV (1 verified with photo + reply, 1 spam row, 1 archived row)
        const string judgeMeCsv =
            "title,body,rating,review_date,reviewer_name,reviewer_email,product_id,product_handle,reply,reply_date,picture_urls,ip_address,location,curated,verified_buyer,source,id\n" +
            "\"Amazing Gi\",\"Super heavy weave, zero shrinkage.\",5,\"2025-11-20 14:30:00 UTC\",\"Marcus A.\",\"verified@example.com\",1001,\"jitsunami-heritage-gi\",\"Thank you Marcus!\",\"2025-11-21 09:00:00 UTC\",\"https://cdn.judge.me/review1.jpg\",192.0.2.1,\"London, UK\",ok,false,web,jm-rev-1\n" +
            "\"Spam link\",\"Click here for cheap loans\",1,\"2025-11-21 10:00:00 UTC\",\"Spammer\",\"spam@bad.example\",1001,\"jitsunami-heritage-gi\",\"\",\"\",\"\",192.0.2.2,\"\",spam,false,web,jm-rev-2\n" +
            "\"Old hidden review\",\"Archived entry\",2,\"2025-11-22 10:00:00 UTC\",\"Hidden User\",\"hidden@example.com\",1001,\"jitsunami-heritage-gi\",\"\",\"\",\"\",192.0.2.3,\"\",archived,false,web,jm-rev-3\n";

        var run = await ImportReviewsAsync(dataSyncService, "judgeme-reviews.csv", judgeMeCsv);
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsCreated.ShouldBe(3);

        await using (var db = _fixture.CreateDbContext())
        {
            var imported = await db.ProductReviews.OrderBy(r => r.ExternalReviewId).ToListAsync();
            imported.Count.ShouldBe(3);

            var r1 = imported.Single(r => r.ExternalReviewId == "jm-rev-1");
            r1.ProductRootId.ShouldBe(productRoot.Id);
            r1.Status.ShouldBe(ReviewStatus.Approved);
            // Cross-matched against imported invoice/customer -> upgraded to verified buyer!
            r1.IsVerifiedBuyer.ShouldBeTrue();
            r1.CustomerId.ShouldBe(customer.Id);
            r1.InvoiceId.ShouldBe(invoice.Id);
            r1.MerchantReply.ShouldBe("Thank you Marcus!");
            r1.PhotosJson.ShouldNotBeNullOrWhiteSpace();
            r1.PhotosJson.ShouldNotContain("cdn.judge.me"); // Localized into media storage

            // A customer took the photo, so it must not say where
            _fixture.GetService<IDataSyncMediaService>().ShouldBeOfType<StubDataSyncMediaService>()
                .Requests.Last(r => r.ImageUrl == "https://cdn.judge.me/review1.jpg").RemoveHiddenData.ShouldBeTrue();

            // Spam & archived rows MUST be quarantined (never auto-published!)
            imported.Single(r => r.ExternalReviewId == "jm-rev-2").Status.ShouldBe(ReviewStatus.Spam);
            imported.Single(r => r.ExternalReviewId == "jm-rev-3").Status.ShouldBe(ReviewStatus.Rejected);
        }

        // 3. Re-importing the exact same CSV deduplicates by ExternalReviewId (0 new rows created)
        var reimport = await ImportReviewsAsync(dataSyncService, "judgeme-reviews-again.csv", judgeMeCsv, opts =>
        {
            opts.UpdateMode = DataSyncUpdateMode.CreateOnly;
        });
        reimport.Status.ShouldBe(DataSyncRunStatus.Completed);
        reimport.ItemsCreated.ShouldBe(0);
        reimport.ItemsSkipped.ShouldBe(3);

        // 4. Export Reviews to CSV and verify columns & data
        var exportStart = await dataSyncService.StartExportAsync(new StartDataSyncExportDto
        {
            EntityType = DataSyncEntityType.Reviews,
            SourceAdapterAlias = ReviewsCsvSourceAdapter.AdapterAlias
        }, "test-user", "Test Admin");
        exportStart.Success.ShouldBeTrue();
        (await dataSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

        var exportRun = await dataSyncService.GetRunAsync(exportStart.ResultObject!.Id);
        exportRun!.Status.ShouldBe(DataSyncRunStatus.Completed);
        var artifact = await dataSyncService.OpenRunArtifactAsync(exportRun.Id, "export");
        artifact.ShouldNotBeNull();
        string exportedCsv;
        await using (artifact.Value.Stream)
        using (var reader = new StreamReader(artifact.Value.Stream, Encoding.UTF8))
        {
            exportedCsv = await reader.ReadToEndAsync();
        }
        exportedCsv.ShouldContain("jitsunami-heritage-gi");
        exportedCsv.ShouldContain("Amazing Gi");
        exportedCsv.ShouldContain("Thank you Marcus!");

        // 5. Revert run cleanly deletes imported reviews
        var revertRes = await dataSyncService.RevertRunAsync(run.Id);
        revertRes.Success.ShouldBeTrue(string.Join("; ", revertRes.Messages.Select(m => m.Message)));

        await using (var dbAfterRevert = _fixture.CreateDbContext())
        {
            (await dbAfterRevert.ProductReviews.CountAsync()).ShouldBe(0);
        }
    }

    [Fact]
    public async Task DataSyncApiController_EnforcesReviewsRbacForTemplateAndExport()
    {
        var dataSyncMock = new Mock<IDataSyncService>();
        var backOfficeAccessor = new Mock<IBackOfficeSecurityAccessor>();
        var permMock = new Mock<IMerchelloCurrentUserPermissionService>();
        permMock.Setup(p => p.HasPermission(It.IsAny<string>())).Returns(false);

        var controller = new DataSyncApiController(
            dataSyncMock.Object,
            backOfficeAccessor.Object,
            permMock.Object);

        // Without Reviews.Read -> 403 Forbid
        var deniedTemplate = await controller.DownloadTemplate(DataSyncEntityType.Reviews);
        deniedTemplate.ShouldBeOfType<ForbidResult>();

        var deniedExport = await controller.StartExport(new StartDataSyncExportDto
        {
            EntityType = DataSyncEntityType.Reviews,
            SourceAdapterAlias = ReviewsCsvSourceAdapter.AdapterAlias
        });
        deniedExport.ShouldBeOfType<ForbidResult>();

        // With Reviews.Read -> Template download allowed
        permMock.Setup(p => p.HasPermission(MerchelloPermissions.Reviews.Read)).Returns(true);
        dataSyncMock.Setup(s => s.GenerateTemplateCsvAsync(DataSyncEntityType.Reviews, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Encoding.UTF8.GetBytes("ProductHandle,Rating,Body\n"), "merchello-reviews-template.csv"));

        var allowedTemplate = await controller.DownloadTemplate(DataSyncEntityType.Reviews);
        allowedTemplate.ShouldBeOfType<FileContentResult>();
    }

    private static async Task<DataSyncRunDto> ImportReviewsAsync(
        IDataSyncService dataSyncService,
        string fileName,
        string csv,
        Action<DataSyncImportOptionsDto>? configureOptions = null)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = fileName
        });
        sessionRes.Success.ShouldBeTrue(string.Join("; ", sessionRes.Messages.Select(m => m.Message)));
        var session = sessionRes.ResultObject!;
        session.EntityType.ShouldBe(DataSyncEntityType.Reviews);

        if (configureOptions != null)
        {
            configureOptions(session.Options);
            var updated = await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto
            {
                Options = session.Options
            });
            updated.Success.ShouldBeTrue(string.Join("; ", updated.Messages.Select(m => m.Message)));
        }

        var commitRes = await dataSyncService.CommitSessionAsync(session.Id, "test-user", "Test Admin");
        commitRes.Success.ShouldBeTrue(string.Join("; ", commitRes.Messages.Select(m => m.Message)));

        (await dataSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        var finalRun = await dataSyncService.GetRunAsync(commitRes.ResultObject!.Id);
        finalRun.ShouldNotBeNull();
        return finalRun!;
    }
}
