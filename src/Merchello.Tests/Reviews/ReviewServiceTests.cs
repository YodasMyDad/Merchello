using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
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
        dataBuilder.CreatePayment(invoice, 120m, invoice.CurrencyCode);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, 0m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        dataBuilder.CreateLineItem(order, variant, name: "Pearl Weave Gi - A2", quantity: 1, amount: 120m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reviewService = _fixture.GetService<IReviewService>();

        // 1. Verified buyer submission (authenticated member-linked customer) auto-approves by default
        var verifiedRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            ProductId = variant.Id,
            AuthenticatedCustomerId = customer.Id,
            AuthenticatedCustomerEmail = customer.Email,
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
        verifiedOnlyPage.SortBy.ShouldBe(ReviewSortOrder.MostHelpful);
        verifiedOnlyPage.Items.Single().MerchantReply.ShouldBe("Oss! Thanks for training in our Pearl Weave Gi.");

        var lowestFirstPage = await reviewService.GetProductReviewsAsync(new StorefrontReviewQueryParameters
        {
            ProductRootId = productRoot.Id,
            SortBy = ReviewSortOrder.LowestRated
        });
        lowestFirstPage.TotalItems.ShouldBe(2);
        lowestFirstPage.SortBy.ShouldBe(ReviewSortOrder.LowestRated);
        lowestFirstPage.Items.First().Rating.ShouldBe(4);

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

    [Fact]
    public async Task S09_01_And_S14_02_UnauthenticatedAuthorEmailMatchingBuyer_DoesNotGrantVerifiedBuyerOrAutoApprove()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Spoof Target Gi", taxGroup);
        var variant = dataBuilder.CreateProduct("Spoof Target Gi - A2", productRoot, 120m);
        var victim = dataBuilder.CreateCustomer("victim@example.com", "Victim", "Buyer");
        var invoice = dataBuilder.CreateInvoice("victim@example.com", 120m, victim);
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, 0m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        dataBuilder.CreateLineItem(order, variant, name: "Spoof Target Gi - A2", quantity: 1, amount: 120m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reviewService = _fixture.GetService<IReviewService>();

        // 1. Anonymous caller spoofing victim's email must NOT receive IsVerifiedBuyer, victim attribution, or auto-approval
        var spoofedRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            AuthorName = "Anonymous Attacker",
            AuthorEmail = "victim@example.com",
            Rating = 1,
            Title = "Fake verified review",
            Body = "Attempting verified buyer spoofing."
        });

        spoofedRes.Success.ShouldBeTrue(string.Join("; ", spoofedRes.Messages.Select(m => m.Message)));
        spoofedRes.ResultObject!.IsVerifiedBuyer.ShouldBeFalse();

        await using (var dbCheck = _fixture.CreateDbContext())
        {
            var persisted = await dbCheck.ProductReviews.SingleAsync(r => r.Id == spoofedRes.ResultObject.Id);
            persisted.IsVerifiedBuyer.ShouldBeFalse();
            persisted.Status.ShouldBe(ReviewStatus.Pending);
            persisted.CustomerId.ShouldBeNull();
            persisted.InvoiceId.ShouldBeNull();
            persisted.OrderId.ShouldBeNull();
        }

        // 2. When RequireVerifiedToReview = true, unauthenticated AuthorEmail spoofing is rejected outright
        var settingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await settingsService.GetRuntimeSettingsAsync();
        var prevRequireVerified = runtime.Reviews.RequireVerifiedToReview;
        runtime.Reviews.RequireVerifiedToReview = true;
        try
        {
            var blockedRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthorName = "Anonymous Attacker 2",
                AuthorEmail = "victim@example.com",
                Rating = 1,
                Body = "Should be blocked by RequireVerifiedToReview."
            });
            blockedRes.Success.ShouldBeFalse();
        }
        finally
        {
            runtime.Reviews.RequireVerifiedToReview = prevRequireVerified;
        }
    }

    /// <summary>
    /// Whoever registered somebody else's address could otherwise ask, product by product, what the owner bought.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedBuyer_IgnoresOrdersThatTheAccountMayNotSee(bool isPlacedWithoutAccount)
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Gi", data.CreateTaxGroup("Standard", 20m));
        var product = data.CreateProduct("Gi - A2", root, 120m);
        var customer = data.CreateCustomer("owner@example.com");
        customer.MemberKey = Guid.NewGuid();
        var invoice = data.CreateInvoice(total: 120m, customer: customer);
        if (isPlacedWithoutAccount)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.PlacedWithoutAccount] = true;
        }

        data.CreatePayment(invoice, 120m, invoice.CurrencyCode);
        var warehouse = data.CreateWarehouse("Main");
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Standard", warehouse, 0m));
        data.CreateLineItem(order, product, name: "Gi", quantity: 1, amount: 120m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var review = await _fixture.GetService<IReviewService>().SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = root.Id,
            ProductId = product.Id,
            AuthenticatedCustomerId = customer.Id,
            AuthenticatedCustomerEmail = customer.Email,
            AuthorName = "Sam",
            AuthorEmail = customer.Email,
            Rating = 5,
            Body = "A review of a product that I may never have bought."
        });

        review.Success.ShouldBeTrue(string.Join("; ", review.Messages.Select(m => m.Message)));
        review.ResultObject!.IsVerifiedBuyer.ShouldBe(!isPlacedWithoutAccount);
    }

    [Fact]
    public async Task S09_02_ReviewInvitationToken_CannotBeReplayedAfterSubmission()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("One-Time Token Gi", taxGroup);
        var variant = dataBuilder.CreateProduct("One-Time Token Gi - A2", productRoot, 110m);
        var customer = dataBuilder.CreateCustomer("invitee@example.com", "Invitee", "Buyer");
        var invoice = dataBuilder.CreateInvoice("invitee@example.com", 110m, customer);
        await dataBuilder.SaveChangesAsync();

        var reviewFactory = _fixture.GetService<Core.Reviews.Factories.ReviewFactory>();
        var itemsJson = JsonSerializer.Serialize(
            new[]
            {
                new ReviewInvitationProductItem
                {
                    ProductRootId = productRoot.Id,
                    ProductId = variant.Id,
                    ProductName = productRoot.RootName!,
                    IsReviewed = false
                }
            },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        var (invitation, rawToken) = reviewFactory.CreateInvitation(
            invoiceId: invoice.Id,
            customerEmail: "invitee@example.com",
            customerName: "Invitee Buyer",
            scheduledForUtc: DateTime.UtcNow.AddDays(-1),
            providerAlias: Constants.ReviewProviders.Aliases.Merchello,
            customerId: customer.Id,
            productItemsJson: itemsJson);
        invitation.Status = ReviewInvitationStatus.Sent;
        invitation.SentAtUtc = DateTime.UtcNow.AddHours(-1);
        _fixture.DbContext.ReviewInvitations.Add(invitation);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reviewService = _fixture.GetService<IReviewService>();

        // 1. First submission succeeds and completes the invitation
        var firstRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            AuthorName = "Invitee Buyer",
            Rating = 5,
            Body = "Legitimate invited review.",
            InvitationToken = rawToken
        });
        firstRes.Success.ShouldBeTrue(string.Join("; ", firstRes.Messages.Select(m => m.Message)));
        firstRes.ResultObject!.IsVerifiedBuyer.ShouldBeTrue();

        // 2. Second submission with the same token MUST fail (zero replay)
        var replayRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            AuthorName = "Invitee Buyer",
            Rating = 1,
            Body = "Replay attack attempt.",
            InvitationToken = rawToken
        });
        replayRes.Success.ShouldBeFalse();

        await using var dbCheck = _fixture.CreateDbContext();
        (await dbCheck.ProductReviews.CountAsync(r => r.ProductRootId == productRoot.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task S09_05_UploadPhotoGating_OrphanCleanup_PublishedStoreValidation_AndSafePhotoUrl()
    {
        // 1. UploadPhoto rejects anonymous upload when AllowGuestReviews = false
        var reviewService = _fixture.GetService<IReviewService>();
        var settingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await settingsService.GetRuntimeSettingsAsync();
        var prevAllowGuest = runtime.Reviews.AllowGuestReviews;
        var prevAllowPhoto = runtime.Reviews.AllowPhotoUploads;
        runtime.Reviews.AllowGuestReviews = false;
        runtime.Reviews.AllowPhotoUploads = true;

        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-review-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var hostEnv = new Mock<IHostEnvironment>();
            hostEnv.SetupGet(h => h.ContentRootPath).Returns(tempDir);
            var localPhotoService = new ReviewPhotoService(hostEnv.Object, NullLogger<ReviewPhotoService>.Instance);

            var rateLimiterMock = new Mock<IRateLimiter>();
            rateLimiterMock
                .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
                .Returns(RateLimitResult.Allowed(1, 10));

            var uploadHttpContext = new DefaultHttpContext();
            uploadHttpContext.Request.Headers["X-Requested-With"] = "fetch";
            var controller = new StorefrontReviewsApiController(
                reviewService,
                localPhotoService,
                settingsService,
                rateLimiterMock.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = uploadHttpContext }
            };

            var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52 };
            using var formFileStream = new MemoryStream(pngBytes);
            var formFile = new FormFile(formFileStream, 0, pngBytes.Length, "file", "test.png")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/png"
            };

            var anonResult = await controller.UploadPhoto(formFile);
            anonResult.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);

            // 2. Orphan cleanup deletes old unreferenced photo while preserving referenced review photo
            var dataBuilder = _fixture.CreateDataBuilder();
            var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
            var draftRoot = dataBuilder.CreateProductRoot("Draft Product", taxGroup);
            draftRoot.Status = ProductStatus.Draft;
            var activeRoot = dataBuilder.CreateProductRoot("Active Product", taxGroup);
            await dataBuilder.SaveChangesAsync();

            var keepUpload = await localPhotoService.UploadPhotoAsync(new UploadReviewPhotoParameters
            {
                Content = new MemoryStream(pngBytes),
                FileName = "keep.png",
                ContentType = "image/png",
                Length = pngBytes.Length
            });
            var orphanUpload = await localPhotoService.UploadPhotoAsync(new UploadReviewPhotoParameters
            {
                Content = new MemoryStream(pngBytes),
                FileName = "orphan.png",
                ContentType = "image/png",
                Length = pngBytes.Length
            });
            keepUpload.Success.ShouldBeTrue();
            orphanUpload.Success.ShouldBeTrue();

            var keepToken = keepUpload.ResultObject!.Token;
            var orphanToken = orphanUpload.ResultObject!.Token;
            var photoDir = Path.Combine(tempDir, "App_Data", "Merchello", "ReviewPhotos");
            File.SetLastWriteTimeUtc(Path.Combine(photoDir, keepToken), DateTime.UtcNow.AddHours(-48));
            File.SetLastWriteTimeUtc(Path.Combine(photoDir, orphanToken), DateTime.UtcNow.AddHours(-48));

            var reviewFactory = _fixture.GetService<Core.Reviews.Factories.ReviewFactory>();
            var attachedReview = reviewFactory.CreateReview(
                productRootId: activeRoot.Id,
                authorName: "Photo Author",
                rating: 5,
                body: "Has an attached photo.",
                status: ReviewStatus.Approved,
                photosJson: localPhotoService.SerializePhotos([new ReviewPhotoDescriptor { Id = keepToken, StorageToken = keepToken, Url = localPhotoService.GetPublicUrl(keepToken) }]));
            _fixture.DbContext.ProductReviews.Add(attachedReview);
            await _fixture.DbContext.SaveChangesAsync();
            _fixture.DbContext.ChangeTracker.Clear();

            var cleanupServices = new ServiceCollection();
            cleanupServices.AddSingleton<IReviewPhotoService>(localPhotoService);
            cleanupServices.AddSingleton(_fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Core.Data.MerchelloDbContext>>());
            using var cleanupSp = cleanupServices.BuildServiceProvider();
            var cleanupJob = new ReviewPhotoCleanupJob(
                cleanupSp.GetRequiredService<IServiceScopeFactory>(),
                Mock.Of<IRuntimeState>(),
                Mock.Of<IServerRoleAccessor>(),
                Mock.Of<ISeedDataInstallationState>(),
                NullLogger<ReviewPhotoCleanupJob>.Instance);

            var deletedCount = await cleanupJob.RunCleanupCycleAsync(CancellationToken.None);
            deletedCount.ShouldBe(1);
            localPhotoService.PhotoExists(orphanToken).ShouldBeFalse();
            localPhotoService.PhotoExists(keepToken).ShouldBeTrue();

            // 3. Draft product submission rejected
            runtime.Reviews.AllowGuestReviews = true;
            var draftRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = draftRoot.Id,
                AuthorName = "Guest",
                Rating = 5,
                Body = "Reviewing unpublished draft product."
            });
            draftRes.Success.ShouldBeFalse();

            // 4. Backend photo URL sanitization blocks javascript: and data: URLs
            ReviewService.IsSafePhotoUrl("javascript:alert(1)").ShouldBeFalse();
            ReviewService.IsSafePhotoUrl("data:text/html,<script>alert(1)</script>").ShouldBeFalse();
            ReviewService.IsSafePhotoUrl("//evil.example/x.png").ShouldBeFalse();
            ReviewService.IsSafePhotoUrl("/api/merchello/storefront/reviews/photos/abc.png").ShouldBeTrue();
            ReviewService.IsSafePhotoUrl("https://cdn.example.com/photo.jpg").ShouldBeTrue();
        }
        finally
        {
            runtime.Reviews.AllowGuestReviews = prevAllowGuest;
            runtime.Reviews.AllowPhotoUploads = prevAllowPhoto;
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
