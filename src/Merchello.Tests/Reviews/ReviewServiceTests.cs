using System.Text;
using Merchello.Core;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Reviews;

[Collection("Integration Tests")]
public class ReviewServiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReviewServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task SubmitModerateReplyVoteAndDelete_FullNativeLifecycleWorksEndToEnd()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Pearl Weave Gi", taxGroup);
        productRoot.RootUrl = "products/pearl-weave-gi";
        var variant = dataBuilder.CreateProduct("Pearl Weave Gi - A2", productRoot, 120m);
        var customer = dataBuilder.CreateCustomer("buyer@example.com", "Alex", "Gracie");
        var invoice = dataBuilder.CreateInvoice("buyer@example.com", 120m, customer);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, 0m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        dataBuilder.CreateLineItem(order, variant, name: "Pearl Weave Gi - A2", quantity: 1, amount: 120m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reviewService = _fixture.GetService<IReviewService>();

        // 1. Verified buyer submission auto-approves by default when matching invoice/product exists
        var verifiedRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            ProductId = variant.Id,
            AuthorName = "<b>Alex G.</b>",
            AuthorEmail = "buyer@example.com",
            ReviewerLocation = "London, UK",
            VariantSummary = "A2 / White",
            Rating = 5,
            Title = "<script>alert(1)</script>Built like a tank",
            Body = "Best kimono I have trained in. <img src=x onerror=alert(1)>"
        });

        verifiedRes.Success.ShouldBeTrue(string.Join("; ", verifiedRes.Messages.Select(m => m.Message)));
        var verifiedDto = verifiedRes.ResultObject!;
        verifiedDto.IsVerifiedBuyer.ShouldBeTrue();
        verifiedDto.AuthorName.ShouldBe("Alex G.");
        (verifiedDto.Title ?? string.Empty).ShouldNotContain("<script>");
        verifiedDto.Body.ShouldNotContain("<img");

        // 2. Unverified guest submission stays Pending by default (AutoApproveUnverified = false)
        var guestRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            AuthorName = "Guest Shopper",
            AuthorEmail = "guest@example.com",
            Rating = 4,
            Title = "Nice cut",
            Body = "Looks really smart."
        });

        guestRes.Success.ShouldBeTrue();
        var guestId = guestRes.ResultObject!.Id;

        // 3. Honeypot bot submission is silently rejected
        var botRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            AuthorName = "Spam Bot",
            AuthorEmail = "bot@spam.example",
            Rating = 1,
            Body = "Buy cheap watches",
            WebsiteHoneypot = "https://spam.example"
        });
        botRes.Success.ShouldBeFalse();

        // Storefront summary only counts Approved reviews so far (1 verified 5-star review)
        var summaryBefore = await reviewService.GetProductSummaryAsync(productRoot.Id);
        summaryBefore.TotalReviews.ShouldBe(1);
        summaryBefore.AverageRating.ShouldBe(5.0);
        summaryBefore.VerifiedReviews.ShouldBe(1);

        // 4. Backoffice KPIs & moderation approve the pending guest review
        var storeSummary = await reviewService.GetStoreSummaryAsync();
        storeSummary.PendingCount.ShouldBe(1);
        storeSummary.ApprovedCount.ShouldBe(1);

        var modRes = await reviewService.ModerateReviewAsync(new ModerateReviewParameters
        {
            ReviewId = guestId,
            Status = ReviewStatus.Approved
        });
        modRes.Success.ShouldBeTrue();
        modRes.ResultObject!.Status.ShouldBe(ReviewStatus.Approved);

        var summaryAfter = await reviewService.GetProductSummaryAsync(productRoot.Id);
        summaryAfter.TotalReviews.ShouldBe(2);
        summaryAfter.AverageRating.ShouldBe(4.5);

        // 5. Merchant reply persists and surfaces on storefront query
        var replyRes = await reviewService.SaveMerchantReplyAsync(new SaveMerchantReplyParameters
        {
            ReviewId = verifiedDto.Id,
            Reply = "Oss! Thanks for training in our Pearl Weave Gi.",
            AuthorName = "Store Team"
        });
        replyRes.Success.ShouldBeTrue();
        replyRes.ResultObject!.MerchantReply.ShouldBe("Oss! Thanks for training in our Pearl Weave Gi.");

        // 6. Helpful voting increments once and deduplicates repeat votes from the same voter
        var vote1 = await reviewService.VoteHelpfulAsync(new VoteReviewParameters
        {
            ReviewId = verifiedDto.Id,
            VoterIdentifier = "voter-ip-hash-1",
            IsHelpful = true
        });
        vote1.Success.ShouldBeTrue();
        vote1.ResultObject!.HelpfulYesCount.ShouldBe(1);
        vote1.ResultObject.UserVoteIsHelpful.ShouldBeTrue();

        var voteDuplicate = await reviewService.VoteHelpfulAsync(new VoteReviewParameters
        {
            ReviewId = verifiedDto.Id,
            VoterIdentifier = "voter-ip-hash-1",
            IsHelpful = true
        });
        voteDuplicate.Success.ShouldBeTrue();
        voteDuplicate.ResultObject!.HelpfulYesCount.ShouldBe(1);
        voteDuplicate.ResultObject.UserVoteIsHelpful.ShouldBeTrue();

        // 7. Storefront query sorting & filtering
        var verifiedOnlyPage = await reviewService.GetProductReviewsAsync(new StorefrontReviewQueryParameters
        {
            ProductRootId = productRoot.Id,
            VerifiedOnly = true,
            SortBy = ReviewSortOrder.MostHelpful
        });
        verifiedOnlyPage.TotalItems.ShouldBe(1);
        verifiedOnlyPage.Items.Single().MerchantReply.ShouldBe("Oss! Thanks for training in our Pearl Weave Gi.");

        // 8. Featured carousel surfaces approved >=4 star reviews
        var carousel = await reviewService.GetStoreReviewsCarouselAsync(count: 6, minRating: 4);
        carousel.TotalReviews.ShouldBe(2);
        carousel.Reviews.Count.ShouldBe(2);

        // 9. Delete review removes it cleanly
        var delRes = await reviewService.DeleteReviewAsync(guestId);
        delRes.Success.ShouldBeTrue();

        var summaryFinal = await reviewService.GetProductSummaryAsync(productRoot.Id);
        summaryFinal.TotalReviews.ShouldBe(1);
    }

    [Fact]
    public async Task ReviewPhotoService_ValidatesMagicBytesBlocksSpoofedFilesAndTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"merchello-review-photo-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var hostEnvMock = new Mock<IHostEnvironment>();
            hostEnvMock.SetupGet(e => e.ContentRootPath).Returns(tempRoot);
            var photoService = new ReviewPhotoService(hostEnvMock.Object, NullLogger<ReviewPhotoService>.Instance);

            // Valid PNG magic bytes (89 50 4E 47 0D 0A 1A 0A + padding)
            byte[] validPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
            await using (var pngStream = new MemoryStream(validPng))
            {
                var upload = await photoService.UploadPhotoAsync(new UploadReviewPhotoParameters
                {
                    Content = pngStream,
                    FileName = "my-gi.png",
                    ContentType = "image/png",
                    Length = validPng.Length,
                    MaxSizeMb = 5
                });

                upload.Success.ShouldBeTrue(string.Join("; ", upload.Messages.Select(m => m.Message)));
                var token = upload.ResultObject!.Token;
                photoService.IsValidToken(token).ShouldBeTrue();
                photoService.PhotoExists(token).ShouldBeTrue();

                var readBack = await photoService.ReadPhotoAsync(token);
                readBack.ShouldNotBeNull();
                readBack.Value.ContentType.ShouldBe("image/png");
                readBack.Value.Content.ShouldBe(validPng);

                photoService.DeletePhoto(token);
                photoService.PhotoExists(token).ShouldBeFalse();
            }

            // Spoofed HTML disguised as .jpg MUST be rejected by magic-byte check
            byte[] spoofedHtml = Encoding.UTF8.GetBytes("<!DOCTYPE html><script>alert(1)</script>");
            await using (var spoofStream = new MemoryStream(spoofedHtml))
            {
                var rejected = await photoService.UploadPhotoAsync(new UploadReviewPhotoParameters
                {
                    Content = spoofStream,
                    FileName = "evil.jpg",
                    ContentType = "image/jpeg",
                    Length = spoofedHtml.Length,
                    MaxSizeMb = 5
                });

                rejected.Success.ShouldBeFalse();
            }

            // Path traversal tokens MUST be rejected
            photoService.IsValidToken("../appsettings.json").ShouldBeFalse();
            photoService.IsValidToken("..\\..\\secret.jpg").ShouldBeFalse();
            (await photoService.ReadPhotoAsync("../appsettings.json")).ShouldBeNull();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MultiStoreIsolation_ReviewsRemainStrictlyPartitionedPerStore()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "uk-store", DisplayName = "UK Store", IsDefault = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "us-store", DisplayName = "US Store", IsDefault = false };
        _fixture.DbContext.MerchelloStores.AddRange(storeA, storeB);

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Rashguard Pro", taxGroup);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = _fixture.GetService<IStoreContext>();
        var reviewService = _fixture.GetService<IReviewService>();

        using (storeContext.BeginScope(storeA.Id))
        {
            var rA = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthorName = "UK Reviewer",
                AuthorEmail = "uk@example.com",
                Rating = 5,
                Body = "Brilliant UK quality."
            });
            rA.Success.ShouldBeTrue();
            await reviewService.ModerateReviewAsync(new ModerateReviewParameters
            {
                ReviewId = rA.ResultObject!.Id,
                Status = ReviewStatus.Approved
            });
        }

        using (storeContext.BeginScope(storeB.Id))
        {
            var rB = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthorName = "US Reviewer",
                AuthorEmail = "us@example.com",
                Rating = 3,
                Body = "Runs a little snug."
            });
            rB.Success.ShouldBeTrue();
            await reviewService.ModerateReviewAsync(new ModerateReviewParameters
            {
                ReviewId = rB.ResultObject!.Id,
                Status = ReviewStatus.Approved
            });

            var summaryB = await reviewService.GetProductSummaryAsync(productRoot.Id);
            summaryB.TotalReviews.ShouldBe(1);
            summaryB.AverageRating.ShouldBe(3.0);

            var adminPageB = await reviewService.QueryReviewsAsync(new ReviewQueryParameters());
            adminPageB.TotalItems.ShouldBe(1);
            adminPageB.Items.Single().AuthorName.ShouldBe("US Reviewer");
        }

        using (storeContext.BeginScope(storeA.Id))
        {
            var summaryA = await reviewService.GetProductSummaryAsync(productRoot.Id);
            summaryA.TotalReviews.ShouldBe(1);
            summaryA.AverageRating.ShouldBe(5.0);
        }
    }

    [Fact]
    public async Task CustomerPrivacyErasureMergeAndDsar_HandleReviewsAndInvitationsCleanly()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("BJJ Belt", taxGroup);
        var primary = dataBuilder.CreateCustomer("primary@example.com", "Primary", "User");
        var duplicate = dataBuilder.CreateCustomer("duplicate@example.com", "Dup", "User");
        var invoice = dataBuilder.CreateInvoice("duplicate@example.com", 30m, duplicate);
        await dataBuilder.SaveChangesAsync();

        var reviewFactory = _fixture.GetService<Core.Reviews.Factories.ReviewFactory>();
        var review = reviewFactory.CreateReview(
            productRootId: productRoot.Id,
            authorName: "Dup User",
            rating: 5,
            body: "Great purple belt.",
            status: ReviewStatus.Approved,
            authorEmail: "duplicate@example.com",
            reviewerLocation: "Manchester",
            customerId: duplicate.Id,
            invoiceId: invoice.Id,
            isVerifiedBuyer: true);
        var (invitation, _) = reviewFactory.CreateInvitation(
            invoiceId: invoice.Id,
            customerEmail: "duplicate@example.com",
            customerName: "Dup User",
            scheduledForUtc: DateTime.UtcNow.AddDays(5),
            providerAlias: Constants.ReviewProviders.Aliases.Merchello,
            customerId: duplicate.Id);

        _fixture.DbContext.ProductReviews.Add(review);
        _fixture.DbContext.ReviewInvitations.Add(invitation);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Merge duplicate -> primary reassigns reviews & invitations
        var mergeService = _fixture.GetService<ICustomerMergeService>();
        var mergeResult = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = duplicate.Id,
            TargetCustomerId = primary.Id
        });
        mergeResult.Success.ShouldBeTrue(string.Join("; ", mergeResult.Messages.Select(m => m.Message)));

        await using (var dbCheck = _fixture.CreateDbContext())
        {
            var reassignedReview = await dbCheck.ProductReviews.SingleAsync(r => r.Id == review.Id);
            reassignedReview.CustomerId.ShouldBe(primary.Id);
            var reassignedInv = await dbCheck.ReviewInvitations.SingleAsync(i => i.Id == invitation.Id);
            reassignedInv.CustomerId.ShouldBe(primary.Id);
        }

        // 2. DSAR contributor exports reviews & invitations for primary customer
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var dsarResult = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = primary.Id
        });
        dsarResult.Success.ShouldBeTrue();
        dsarResult.ResultObject.ShouldNotBeNull();
        var dsarJson = System.Text.Json.JsonSerializer.Serialize(dsarResult.ResultObject);
        dsarJson.ShouldContain("Great purple belt.");
        dsarJson.ShouldContain("\"reviews\"");

        // 3. GDPR Right-to-Erasure anonymizes reviews and cancels/anonymizes invitations
        var eraseResult = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = primary.Id,
            Reason = "GDPR test erasure"
        });
        eraseResult.Success.ShouldBeTrue(string.Join("; ", eraseResult.Messages.Select(m => m.Message)));

        await using (var dbAfter = _fixture.CreateDbContext())
        {
            var anonymizedReview = await dbAfter.ProductReviews.SingleAsync(r => r.Id == review.Id);
            anonymizedReview.IsAnonymized.ShouldBeTrue();
            anonymizedReview.AuthorName.ShouldBe("Anonymous");
            anonymizedReview.AuthorEmail.ShouldBeNull();
            anonymizedReview.ReviewerLocation.ShouldBeNull();

            var anonymizedInv = await dbAfter.ReviewInvitations.SingleAsync(i => i.Id == invitation.Id);
            anonymizedInv.Status.ShouldBe(ReviewInvitationStatus.Cancelled);
            anonymizedInv.CustomerEmail.ShouldNotContain("duplicate@example.com");
        }
    }
}
