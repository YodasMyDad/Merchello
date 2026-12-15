using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// DataSync processor for importing and exporting product reviews from Judge.me, REVIEWS.io, Feefo,
/// Trustpilot, Yotpo, and generic CSV files, including verified-buyer order matching and photo media localization.
/// </summary>
public class ReviewDataSyncProcessor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IDataSyncMediaService mediaService,
    ReviewFactory reviewFactory,
    IReviewPhotoService photoService,
    DataSyncIssueFactory issueFactory,
    DataSyncRunRecordFactory runRecordFactory,
    IMediaUrlResolver mediaUrlResolver,
    ICacheService cacheService,
    ILogger<ReviewDataSyncProcessor> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncEntityProcessor
{
    private const int BatchSize = 50;
    internal int ExportBatchSize { get; set; } = 500;

    public DataSyncEntityType EntityType => DataSyncEntityType.Reviews;

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var run = context.Run;
        var options = context.Options;
        var mappedRows = context.Document.Rows
            .Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap))
            .ToList();

        if (mappedRows.Count == 0)
        {
            return result;
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

        // 1. Preload product catalog lookups, existing customers/invoices for verified-buyer matching, and existing reviews
        Dictionary<string, Guid> handleToRootId = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, (Guid ProductRootId, Guid ProductId, string? VariantName)> skuToProduct = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Guid> externalProductIdToRootId = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Guid> emailToCustomerId = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<(string Email, Guid ProductRootId), (Guid InvoiceId, Guid OrderId, Guid? CustomerId)> purchaseLookup = new();
        Dictionary<string, Guid> existingByExternalId = new(StringComparer.OrdinalIgnoreCase);
        bool runPersistedInDb;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            runPersistedInDb = await readScope.ExecuteWithContextAsync(async db =>
            {
                var rootQuery = db.RootProducts.AsNoTracking();
                if (allowedProductRootIds != null)
                {
                    rootQuery = allowedProductRootIds.Count == 0
                        ? rootQuery.Where(_ => false)
                        : rootQuery.Where(r => allowedProductRootIds.Contains(r.Id));
                }

                var roots = await rootQuery
                    .Select(r => new
                    {
                        r.Id,
                        r.RootUrl,
                        r.RootName,
                        r.ExtendedData,
                        Variants = r.Products.Select(p => new { p.Id, p.Sku, p.Name }).ToList()
                    })
                    .ToListAsync(ct);

                foreach (var root in roots)
                {
                    if (!string.IsNullOrWhiteSpace(root.RootUrl))
                    {
                        var normalizedUrl = NormalizeHandle(root.RootUrl);
                        handleToRootId.TryAdd(normalizedUrl, root.Id);
                        handleToRootId.TryAdd(root.RootUrl.Trim().Trim('/'), root.Id);
                    }

                    if (root.ExtendedData != null)
                    {
                        if (root.ExtendedData.TryGetValue("Shopify:Handle", out var shopifyHandleObj))
                        {
                            var shopifyHandle = shopifyHandleObj?.UnwrapJsonElement()?.ToString();
                            if (!string.IsNullOrWhiteSpace(shopifyHandle))
                            {
                                handleToRootId.TryAdd(NormalizeHandle(shopifyHandle), root.Id);
                            }
                        }

                        if (root.ExtendedData.TryGetValue("Shopify:ProductId", out var shopifyIdObj))
                        {
                            var shopifyId = shopifyIdObj?.UnwrapJsonElement()?.ToString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(shopifyId))
                            {
                                externalProductIdToRootId.TryAdd(shopifyId, root.Id);
                            }
                        }
                    }

                    foreach (var v in root.Variants)
                    {
                        if (!string.IsNullOrWhiteSpace(v.Sku))
                        {
                            var variantLabel = !string.IsNullOrWhiteSpace(v.Name) &&
                                !string.Equals(v.Name, root.RootName, StringComparison.OrdinalIgnoreCase)
                                ? v.Name
                                : null;
                            skuToProduct.TryAdd(v.Sku.Trim(), (root.Id, v.Id, variantLabel));
                        }
                    }
                }

                // Collect unique reviewer emails from CSV so we only query matching Customers & Invoices
                var csvEmails = mappedRows
                    .Select(r => r.Get("AuthorEmail")?.Trim().ToLowerInvariant())
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Cast<string>()
                    .ToList();

                if (csvEmails.Count > 0)
                {
                    foreach (var chunk in csvEmails.Chunk(200))
                    {
                        var chunkList = chunk.ToList();
                        var customers = await db.Customers
                            .AsNoTracking()
                            .Where(c => !c.IsAnonymized && c.Email != null && chunkList.Contains(c.Email.ToLower()))
                            .Select(c => new { c.Id, c.Email })
                            .ToListAsync(ct);

                        foreach (var c in customers)
                        {
                            if (!string.IsNullOrWhiteSpace(c.Email))
                            {
                                emailToCustomerId.TryAdd(c.Email.Trim().ToLowerInvariant(), c.Id);
                            }
                        }

                        var invoices = await db.Invoices
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, i => i.StoreId)
                            .Where(i => !i.IsDeleted && !i.IsCancelled &&
                                        i.BillingAddress.Email != null &&
                                        chunkList.Contains(i.BillingAddress.Email.ToLower()))
                            .Select(i => new
                            {
                                i.Id,
                                i.CustomerId,
                                Email = i.BillingAddress.Email
                            })
                            .ToListAsync(ct);

                        if (invoices.Count > 0)
                        {
                            var invIds = invoices.Select(x => x.Id).ToList();
                            var invMap = invoices.ToDictionary(x => x.Id);

                            var lines = await db.Orders
                                .AsNoTracking()
                                .Where(o => invIds.Contains(o.InvoiceId))
                                .SelectMany(o => o.LineItems!, (o, li) => new
                                {
                                    o.InvoiceId,
                                    OrderId = o.Id,
                                    li.ProductId
                                })
                                .Where(x => x.ProductId.HasValue)
                                .ToListAsync(ct);

                            var variantIds = lines.Select(l => l.ProductId!.Value).Distinct().ToList();
                            var variantToRoot = await db.Products
                                .AsNoTracking()
                                .Where(p => variantIds.Contains(p.Id))
                                .Select(p => new { p.Id, p.ProductRootId })
                                .ToDictionaryAsync(p => p.Id, p => p.ProductRootId, ct);

                            foreach (var line in lines)
                            {
                                if (!line.ProductId.HasValue ||
                                    !variantToRoot.TryGetValue(line.ProductId.Value, out var prId) ||
                                    !invMap.TryGetValue(line.InvoiceId, out var inv) ||
                                    string.IsNullOrWhiteSpace(inv.Email))
                                {
                                    continue;
                                }

                                var key = (inv.Email.Trim().ToLowerInvariant(), prId);
                                purchaseLookup.TryAdd(key, (inv.Id, line.OrderId, inv.CustomerId != Guid.Empty ? inv.CustomerId : null));
                            }
                        }
                    }
                }

                // Preload existing external review IDs for store scope
                var existingReviews = await db.ProductReviews
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.ExternalReviewId != null)
                    .Select(r => new { r.Id, r.ExternalReviewId })
                    .ToListAsync(ct);

                foreach (var er in existingReviews)
                {
                    if (!string.IsNullOrWhiteSpace(er.ExternalReviewId))
                    {
                        existingByExternalId.TryAdd(er.ExternalReviewId.Trim(), er.Id);
                    }
                }

                return await db.DataSyncRuns.AsNoTracking().AnyAsync(r => r.Id == run.Id, ct);
            });
            readScope.Complete();
        }

        // Media localization caches (strictly outside any EFCoreScope!)
        Dictionary<string, int> folderCache = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Guid?> imageSessionCache = new(StringComparer.OrdinalIgnoreCase);
        var photosLocalized = 0;
        var verifiedMatched = 0;
        var spamQuarantined = 0;

        // 2. Process rows in batches (download media outside scope, then commit batch inside short write scope)
        var totalRows = mappedRows.Count;
        var processed = 0;

        foreach (var batch in mappedRows.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            List<PreparedReviewRow> preparedBatch = new(batch.Length);

            foreach (var row in batch)
            {
                processed++;
                var rowNumber = row.RowNumber;

                var ratingVal = row.GetInt("Rating");
                if (!ratingVal.HasValue || ratingVal.Value is < 1 or > 5)
                {
                    result.Issues.Add(issueFactory.Create(
                        run.Id,
                        DataSyncIssueSeverity.Error,
                        DataSyncStage.Import,
                        "invalid_review_rating",
                        "Review rating must be an integer between 1 and 5.",
                        rowNumber: rowNumber,
                        field: "Rating",
                        rawValue: row.Get("Rating")));
                    result.ItemsSkipped++;
                    continue;
                }

                var rawBody = ReviewPhotoService.SanitizePlainText(row.Get("Body"), 5000);
                var rawTitle = ReviewPhotoService.SanitizePlainText(row.Get("Title"), 200);
                if (string.IsNullOrWhiteSpace(rawBody))
                {
                    rawBody = rawTitle;
                }

                if (string.IsNullOrWhiteSpace(rawBody))
                {
                    result.Issues.Add(issueFactory.Create(
                        run.Id,
                        DataSyncIssueSeverity.Warning,
                        DataSyncStage.Import,
                        "empty_review_body",
                        "Review has no body or title text and was skipped.",
                        rowNumber: rowNumber,
                        field: "Body"));
                    result.ItemsSkipped++;
                    continue;
                }

                var authorName = ReviewPhotoService.SanitizePlainText(row.Get("AuthorName"), 200);
                if (string.IsNullOrWhiteSpace(authorName))
                {
                    authorName = "Verified Customer";
                }

                // Match ProductRoot via handle -> SKU -> ExternalProductId
                var rawHandle = row.Get("ProductHandle");
                var rawSku = row.Get("ProductSku");
                var rawExternalProdId = row.Get("ExternalProductId");

                Guid? productRootId = null;
                Guid? productId = null;
                var variantSummary = ReviewPhotoService.SanitizePlainText(row.Get("VariantSummary"), 300);

                if (!string.IsNullOrWhiteSpace(rawHandle) &&
                    handleToRootId.TryGetValue(NormalizeHandle(rawHandle), out var rootByHandle))
                {
                    productRootId = rootByHandle;
                }

                if (!string.IsNullOrWhiteSpace(rawSku) &&
                    skuToProduct.TryGetValue(rawSku.Trim(), out var skuMatch))
                {
                    productRootId ??= skuMatch.ProductRootId;
                    productId = skuMatch.ProductId;
                    if (string.IsNullOrWhiteSpace(variantSummary) && !string.IsNullOrWhiteSpace(skuMatch.VariantName))
                    {
                        variantSummary = skuMatch.VariantName;
                    }
                }

                if (!productRootId.HasValue &&
                    !string.IsNullOrWhiteSpace(rawExternalProdId) &&
                    externalProductIdToRootId.TryGetValue(rawExternalProdId.Trim(), out var rootByExtId))
                {
                    productRootId = rootByExtId;
                }

                if (!productRootId.HasValue)
                {
                    result.Issues.Add(issueFactory.Create(
                        run.Id,
                        DataSyncIssueSeverity.Warning,
                        DataSyncStage.Import,
                        "unmatched_review_product",
                        $"No matching product found for handle '{rawHandle}', SKU '{rawSku}', or product ID '{rawExternalProdId}'.",
                        rowNumber: rowNumber,
                        entityKey: rawHandle ?? rawSku ?? rawExternalProdId,
                        field: "ProductHandle"));
                    result.ItemsSkipped++;
                    continue;
                }

                var authorEmail = row.Get("AuthorEmail")?.Trim();
                var normalizedEmail = string.IsNullOrWhiteSpace(authorEmail) ? null : authorEmail.ToLowerInvariant();
                var location = ReviewPhotoService.SanitizePlainText(row.Get("ReviewerLocation"), 150);
                var reviewedAtUtc = ParseReviewDateUtc(row.Get("DateReviewedUtc")) ?? DateTime.UtcNow;
                var rawReply = ReviewPhotoService.SanitizePlainText(row.Get("MerchantReply"), 4000);
                var replyDateUtc = ParseReviewDateUtc(row.Get("MerchantReplyDateUtc"));
                var source = row.Get("Source")?.Trim();
                var curated = row.Get("Curated")?.Trim();
                var rawStatus = row.Get("Status")?.Trim();
                var status = ResolveReviewStatus(curated, rawStatus);
                if (status is ReviewStatus.Spam or ReviewStatus.Rejected)
                {
                    spamQuarantined++;
                }

                // Verified-buyer cross-match against Customers & Invoices + source signal
                Guid? customerId = null;
                Guid? invoiceId = null;
                Guid? orderId = null;
                var isVerifiedBuyer = IsVerifiedSignal(row.Get("IsVerifiedBuyer"), source);

                if (normalizedEmail != null)
                {
                    if (emailToCustomerId.TryGetValue(normalizedEmail, out var cid))
                    {
                        customerId = cid;
                    }

                    if (purchaseLookup.TryGetValue((normalizedEmail, productRootId.Value), out var purchase))
                    {
                        isVerifiedBuyer = true;
                        invoiceId = purchase.InvoiceId;
                        orderId = purchase.OrderId;
                        customerId ??= purchase.CustomerId;
                    }
                }

                if (isVerifiedBuyer)
                {
                    verifiedMatched++;
                }

                // Build deterministic ExternalReviewId for idempotent re-imports
                var externalReviewId = row.Get("ExternalReviewId")?.Trim();
                if (string.IsNullOrWhiteSpace(externalReviewId))
                {
                    externalReviewId = ComputeDeterministicReviewKey(
                        productRootId.Value,
                        normalizedEmail ?? authorName.ToLowerInvariant(),
                        reviewedAtUtc,
                        ratingVal.Value,
                        rawBody);
                }
                else if (externalReviewId.Length > 200)
                {
                    externalReviewId = externalReviewId[..200];
                }

                // Localize review photos outside DB scope (SSRF-safe via IDataSyncMediaService)
                List<ReviewPhotoDescriptor> photoDescriptors = [];
                var pictureUrls = SplitPictureUrls(row.Get("PictureUrls"));
                if (pictureUrls.Count > 0)
                {
                    var folderSlug = !string.IsNullOrWhiteSpace(rawHandle)
                        ? NormalizeHandle(rawHandle)
                        : productRootId.Value.ToString("N")[..12];

                    foreach (var picUrl in pictureUrls.Take(10))
                    {
                        if (options.LocalizeReviewPhotos)
                        {
                            try
                            {
                                var parentFolderId = mediaService.EnsureProductFolder($"reviews-{folderSlug}", folderCache);
                                var mediaKey = await mediaService.ImportImageAsync(new DataSyncImportImageParameters
                                {
                                    RunId = run.Id,
                                    Handle = folderSlug,
                                    Field = "PictureUrls",
                                    ImageUrl = picUrl,
                                    ParentMediaId = parentFolderId,
                                    AltText = $"{authorName} review photo",
                                    RowNumber = rowNumber,
                                    ContinueOnFailure = options.ContinueOnImageFailure,
                                    SessionCache = imageSessionCache,
                                    Issues = result.Issues
                                }, ct);

                                if (mediaKey.HasValue)
                                {
                                    var resolvedUrl = mediaUrlResolver.ResolveMediaUrl(mediaKey)
                                        ?? mediaService.ResolveMediaPublicUrl(mediaKey.Value.ToString(), null)
                                        ?? string.Empty;
                                    photoDescriptors.Add(new ReviewPhotoDescriptor
                                    {
                                        Id = mediaKey.Value.ToString("N"),
                                        MediaKey = mediaKey.Value,
                                        Url = resolvedUrl,
                                        AltText = $"{authorName} review photo"
                                    });
                                    photosLocalized++;
                                }
                            }
                            catch (Exception ex)
                            {
                                logger.LogWarning(ex, "Failed localizing review photo '{Url}' on row {Row}.", picUrl, rowNumber);
                                result.Issues.Add(issueFactory.Create(
                                    run.Id,
                                    DataSyncIssueSeverity.Warning,
                                    DataSyncStage.Import,
                                    "review_photo_download_failed",
                                    $"Could not localize review photo '{picUrl}': {ex.Message}",
                                    rowNumber: rowNumber,
                                    entityKey: externalReviewId,
                                    field: "PictureUrls"));
                            }
                        }
                        else if (UrlSecurityValidator.TryValidatePublicHttpUrl(picUrl, requireHttps: true, out var safeUri, out _))
                        {
                            photoDescriptors.Add(new ReviewPhotoDescriptor
                            {
                                Id = Guid.NewGuid().ToString("N"),
                                Url = safeUri!.ToString(),
                                AltText = $"{authorName} review photo"
                            });
                        }
                    }
                }

                preparedBatch.Add(new PreparedReviewRow(
                    RowNumber: rowNumber,
                    ProductRootId: productRootId.Value,
                    ProductId: productId,
                    CustomerId: customerId,
                    InvoiceId: invoiceId,
                    OrderId: orderId,
                    AuthorName: authorName,
                    AuthorEmail: authorEmail,
                    ReviewerLocation: location,
                    VariantSummary: variantSummary,
                    Rating: ratingVal.Value,
                    Title: rawTitle,
                    Body: rawBody,
                    Status: status,
                    IsVerifiedBuyer: isVerifiedBuyer,
                    MerchantReply: rawReply,
                    MerchantReplyDateUtc: replyDateUtc,
                    PhotosJson: photoService.SerializePhotos(photoDescriptors),
                    SourceProvider: Constants.ReviewProviders.Aliases.Merchello,
                    ExternalReviewId: externalReviewId,
                    DateReviewedUtc: reviewedAtUtc));
            }

            if (preparedBatch.Count > 0)
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
                await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    foreach (var item in preparedBatch)
                    {
                        try
                        {
                            var exists = existingByExternalId.TryGetValue(item.ExternalReviewId, out var existingId);
                            if (exists)
                            {
                                if (options.UpdateMode == DataSyncUpdateMode.CreateOnly)
                                {
                                    result.ItemsSkipped++;
                                    continue;
                                }

                                var existing = await db.ProductReviews.FirstOrDefaultAsync(r => r.Id == existingId, ct);
                                if (existing == null)
                                {
                                    result.ItemsSkipped++;
                                    continue;
                                }

                                if (options.UpdateMode == DataSyncUpdateMode.CreateAndUpdate)
                                {
                                    existing.Rating = item.Rating;
                                    existing.Title = string.IsNullOrWhiteSpace(item.Title) ? null : item.Title;
                                    existing.Body = item.Body;
                                    existing.Status = item.Status;
                                    existing.IsVerifiedBuyer = existing.IsVerifiedBuyer || item.IsVerifiedBuyer;
                                    existing.ReviewerLocation = string.IsNullOrWhiteSpace(item.ReviewerLocation) ? existing.ReviewerLocation : item.ReviewerLocation;
                                    existing.VariantSummary = string.IsNullOrWhiteSpace(item.VariantSummary) ? existing.VariantSummary : item.VariantSummary;
                                    existing.MerchantReply = string.IsNullOrWhiteSpace(item.MerchantReply) ? existing.MerchantReply : item.MerchantReply;
                                    existing.MerchantReplyDateUtc = item.MerchantReplyDateUtc ?? existing.MerchantReplyDateUtc;
                                    if (!string.IsNullOrWhiteSpace(item.PhotosJson))
                                    {
                                        existing.PhotosJson = item.PhotosJson;
                                    }
                                }
                                else // PatchNonEmpty
                                {
                                    if (string.IsNullOrWhiteSpace(existing.Title) && !string.IsNullOrWhiteSpace(item.Title))
                                    {
                                        existing.Title = item.Title;
                                    }

                                    if (string.IsNullOrWhiteSpace(existing.MerchantReply) && !string.IsNullOrWhiteSpace(item.MerchantReply))
                                    {
                                        existing.MerchantReply = item.MerchantReply;
                                        existing.MerchantReplyDateUtc = item.MerchantReplyDateUtc ?? DateTime.UtcNow;
                                    }

                                    if (string.IsNullOrWhiteSpace(existing.PhotosJson) && !string.IsNullOrWhiteSpace(item.PhotosJson))
                                    {
                                        existing.PhotosJson = item.PhotosJson;
                                    }

                                    if (!existing.IsVerifiedBuyer && item.IsVerifiedBuyer)
                                    {
                                        existing.IsVerifiedBuyer = true;
                                        existing.InvoiceId ??= item.InvoiceId;
                                        existing.OrderId ??= item.OrderId;
                                        existing.CustomerId ??= item.CustomerId;
                                    }
                                }

                                existing.DateUpdatedUtc = DateTime.UtcNow;
                                result.ItemsUpdated++;

                                var updateRec = runRecordFactory.Create(run.Id, "ProductReview", existing.Id, DataSyncRecordAction.Updated, item.ExternalReviewId);
                                if (runPersistedInDb)
                                {
                                    db.DataSyncRunRecords.Add(updateRec);
                                }

                                result.Records.Add(updateRec);
                                context.SharedRecords.Add(updateRec);
                            }
                            else
                            {
                                var created = reviewFactory.CreateReview(
                                    productRootId: item.ProductRootId,
                                    authorName: item.AuthorName,
                                    rating: item.Rating,
                                    body: item.Body,
                                    storeId: targetStoreId,
                                    productId: item.ProductId,
                                    customerId: item.CustomerId,
                                    invoiceId: item.InvoiceId,
                                    orderId: item.OrderId,
                                    authorEmail: item.AuthorEmail,
                                    reviewerLocation: item.ReviewerLocation,
                                    variantSummary: item.VariantSummary,
                                    title: item.Title,
                                    status: item.Status,
                                    isVerifiedBuyer: item.IsVerifiedBuyer,
                                    photosJson: item.PhotosJson,
                                    sourceProvider: item.SourceProvider,
                                    externalReviewId: item.ExternalReviewId,
                                    dateReviewedUtc: item.DateReviewedUtc,
                                    merchantReply: item.MerchantReply,
                                    merchantReplyDateUtc: item.MerchantReplyDateUtc);

                                db.ProductReviews.Add(created);
                                existingByExternalId[item.ExternalReviewId] = created.Id;
                                result.ItemsCreated++;

                                var createRec = runRecordFactory.Create(run.Id, "ProductReview", created.Id, DataSyncRecordAction.Created, item.ExternalReviewId);
                                if (runPersistedInDb)
                                {
                                    db.DataSyncRunRecords.Add(createRec);
                                }

                                result.Records.Add(createRec);
                                context.SharedRecords.Add(createRec);
                            }
                        }
                        catch (Exception ex)
                        {
                            result.Issues.Add(issueFactory.Create(
                                run.Id,
                                DataSyncIssueSeverity.Error,
                                DataSyncStage.Import,
                                "review_import_exception",
                                $"Failed importing review on row {item.RowNumber}: {ex.Message}",
                                rowNumber: item.RowNumber,
                                entityKey: item.ExternalReviewId));
                            result.ItemsSkipped++;
                        }
                    }

                    await db.SaveChangesAsync(ct);
                    return true;
                });
                writeScope.Complete();
            }

            result.ItemsProcessed = processed;
            if (context.ReportProgressAsync != null)
            {
                await context.ReportProgressAsync(new DataSyncProgressUpdate
                {
                    RunId = run.Id,
                    EntityType = DataSyncEntityType.Reviews,
                    Direction = DataSyncDirection.Import,
                    Status = DataSyncRunStatus.Running,
                    StatusLabel = DataSyncHelpers.GetRunStatusLabel(DataSyncRunStatus.Running),
                    StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(DataSyncRunStatus.Running),
                    Stage = $"Importing reviews ({processed}/{totalRows})...",
                    ProcessedItems = processed,
                    TotalItems = totalRows,
                    CreatedCount = result.ItemsCreated,
                    UpdatedCount = result.ItemsUpdated,
                    SkippedCount = result.ItemsSkipped,
                    WarningCount = result.Issues.Count(i => i.Severity == DataSyncIssueSeverity.Warning),
                    ErrorCount = result.Issues.Count(i => i.Severity == DataSyncIssueSeverity.Error)
                }, ct);
            }
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Reviews, ct);

        result.SummaryMetrics["photosLocalized"] = photosLocalized;
        result.SummaryMetrics["verifiedBuyersMatched"] = verifiedMatched;
        result.SummaryMetrics["quarantinedSpamOrHidden"] = spamQuarantined;
        return result;
    }

    public async Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        List<Dictionary<string, string?>> rows = [];
        var itemCount = 0;

        await foreach (var row in StreamExportRowsAsync(cancellationToken))
        {
            rows.Add(row);
            itemCount++;
        }

        return (itemCount, headers, rows);
    }

    public async Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var itemCount = 0;

        async IAsyncEnumerable<Dictionary<string, string?>> CountingStream()
        {
            await foreach (var row in StreamExportRowsAsync(cancellationToken))
            {
                itemCount++;
                yield return row;
            }
        }

        var rowCount = await csvEngine.WriteCsvAsync(
            outputStream,
            headers,
            CountingStream(),
            sanitizeFormulas: true,
            cancellationToken: cancellationToken);

        return (itemCount, rowCount);
    }

    private async IAsyncEnumerable<Dictionary<string, string?>> StreamExportRowsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Guid? lastId = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            using var scope = efCoreScopeProvider.CreateScope();
            var page = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.ProductReviews
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .OrderBy(r => r.Id)
                    .AsQueryable();

                if (lastId.HasValue)
                {
                    var cursor = lastId.Value;
                    query = query.Where(r => r.Id.CompareTo(cursor) > 0);
                }

                return await query
                    .Take(ExportBatchSize)
                    .Select(r => new
                    {
                        Review = r,
                        ProductHandle = r.ProductRoot != null ? r.ProductRoot.RootUrl : null,
                        DefaultSku = r.ProductRoot != null
                            ? r.ProductRoot.Products.OrderByDescending(p => p.Default).Select(p => p.Sku).FirstOrDefault()
                            : null
                    })
                    .ToListAsync(ct);
            });
            scope.Complete();

            if (page.Count == 0)
            {
                break;
            }

            foreach (var item in page)
            {
                var r = item.Review;
                var photoUrls = photoService.ParsePhotosJson(r.PhotosJson)
                    .Select(p => p.Url)
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .ToList();

                yield return new Dictionary<string, string?>
                {
                    ["product_handle"] = NormalizeHandle(item.ProductHandle),
                    ["sku"] = item.DefaultSku,
                    ["rating"] = r.Rating.ToString(CultureInfo.InvariantCulture),
                    ["title"] = r.Title,
                    ["body"] = r.Body,
                    ["reviewer_name"] = r.AuthorName,
                    ["reviewer_email"] = r.IsAnonymized ? null : r.AuthorEmail,
                    ["location"] = r.ReviewerLocation,
                    ["variant_summary"] = r.VariantSummary,
                    ["review_date"] = r.DateReviewedUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                    ["status"] = r.Status switch
                    {
                        ReviewStatus.Approved => "Published",
                        ReviewStatus.Spam => "Spam",
                        ReviewStatus.Rejected => "Hidden",
                        _ => "Pending"
                    },
                    ["curated"] = r.Status == ReviewStatus.Spam ? "spam" : "ok",
                    ["verified_buyer"] = r.IsVerifiedBuyer ? "true" : "false",
                    ["reply"] = r.MerchantReply,
                    ["reply_date"] = r.MerchantReplyDateUtc?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                    ["picture_urls"] = photoUrls.Count > 0 ? string.Join(", ", photoUrls) : null,
                    ["external_review_id"] = r.ExternalReviewId ?? r.Id.ToString("N")
                };

                lastId = r.Id;
            }

            if (page.Count < ExportBatchSize)
            {
                break;
            }
        }
    }

    public static IReadOnlyList<string> BuildExportHeaders() =>
    [
        "product_handle",
        "sku",
        "rating",
        "title",
        "body",
        "reviewer_name",
        "reviewer_email",
        "location",
        "variant_summary",
        "review_date",
        "status",
        "curated",
        "verified_buyer",
        "reply",
        "reply_date",
        "picture_urls",
        "external_review_id"
    ];

    public static string NormalizeHandle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim().Trim('/');
        if (trimmed.StartsWith("products/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["products/".Length..];
        }

        return trimmed.Trim('/').ToLowerInvariant();
    }

    public static DateTime? ParseReviewDateUtc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cleaned = raw.Trim();
        if (cleaned.EndsWith(" UTC", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^4].Trim();
        }
        else if (cleaned.EndsWith(" GMT", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^4].Trim();
        }

        if (DateTime.TryParse(
                cleaned,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dt))
        {
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        return null;
    }

    public static ReviewStatus ResolveReviewStatus(string? curated, string? status)
    {
        var normCurated = curated?.Trim().ToLowerInvariant();
        var normStatus = status?.Trim().ToLowerInvariant();

        if (normCurated is "spam" || normStatus is "spam")
        {
            return ReviewStatus.Spam;
        }

        if (normCurated is "hidden" or "archived" or "rejected" or "unpublished" ||
            normStatus is "hidden" or "archived" or "rejected" or "unpublished" or "false" or "0")
        {
            return ReviewStatus.Rejected;
        }

        if (normStatus is "pending" or "moderation")
        {
            return ReviewStatus.Pending;
        }

        if (normCurated is "ok" or null or "" &&
            normStatus is "published" or "approved" or "true" or "1" or null or "")
        {
            return ReviewStatus.Approved;
        }

        return ReviewStatus.Pending;
    }

    private static bool IsVerifiedSignal(string? verifiedField, string? source)
    {
        if (!string.IsNullOrWhiteSpace(verifiedField))
        {
            var v = verifiedField.Trim().ToLowerInvariant();
            if (v is "true" or "yes" or "1" or "verified" or "verified-buyer" or "buyer")
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(source))
        {
            var s = source.Trim().ToLowerInvariant();
            if (s is "email" or "shop-app" or "shop_app" or "verified" or "invitation")
            {
                return true;
            }
        }

        return false;
    }

    public static List<string> SplitPictureUrls(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw
            .Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ComputeDeterministicReviewKey(
        Guid productRootId,
        string reviewerIdentity,
        DateTime dateReviewedUtc,
        int rating,
        string body)
    {
        var bodyPrefix = body.Length > 120 ? body[..120] : body;
        var payload = $"{productRootId:N}|{reviewerIdentity}|{dateReviewedUtc:O}|{rating}|{bodyPrefix}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return "hash:" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private sealed record PreparedReviewRow(
        int RowNumber,
        Guid ProductRootId,
        Guid? ProductId,
        Guid? CustomerId,
        Guid? InvoiceId,
        Guid? OrderId,
        string AuthorName,
        string? AuthorEmail,
        string? ReviewerLocation,
        string? VariantSummary,
        int Rating,
        string? Title,
        string Body,
        ReviewStatus Status,
        bool IsVerifiedBuyer,
        string? MerchantReply,
        DateTime? MerchantReplyDateUtc,
        string? PhotosJson,
        string SourceProvider,
        string ExternalReviewId,
        DateTime DateReviewedUtc);
}
