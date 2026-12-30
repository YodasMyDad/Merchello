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
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncEntityProcessor, IDataSyncImportPlanner
{
    private const int BatchSize = 50;
    private const string UnclearStatus =
        "the columns \"status\" and \"curated\" say different things, and the review keeps its status. Spam in one of them is enough. To publish a spam review, change both.";
    private const string UnclearReview =
        "the row has no review ID, and it can be a review that exists already, so it was skipped. Fill in the ID from the export, or the author, date and text of the review.";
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

        var targetStoreId = storeContext?.GetStampStoreId();
        var isDefaultStore = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext) == null;
        var plan = context.Plan;
        var lookups = await LoadLookupsAsync(mappedRows, ct);
        var rowsByReview = GroupByReview(mappedRows, lookups);
        var repeatedRows = FindRepeatedNewReviews(mappedRows, lookups);
        bool runPersistedInDb;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            runPersistedInDb = await readScope.ExecuteWithContextAsync(async db =>
                await db.DataSyncRuns.AsNoTracking().AnyAsync(r => r.Id == run.Id, ct));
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
            List<ReviewRowUpdate> updates = [];
            var existingReviews = await LoadExportItemsAsync(
                batch.Select(r => FindExistingReviewId(r, lookups)).OfType<Guid>().Distinct().ToList(), ct);

            foreach (var fileRow in batch)
            {
                processed++;
                var row = fileRow;
                var rowNumber = row.RowNumber;
                if (lookups.UnclearRows.Contains(rowNumber))
                {
                    result.Issues.Add(issueFactory.Create(run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import, "review_not_identified",
                        $"Row {rowNumber}: {UnclearReview}", rowNumber: rowNumber, field: "ExternalReviewId"));
                    result.ItemsSkipped++;
                    continue;
                }

                if (FindExistingReviewId(row, lookups) is { } existingReviewId &&
                    existingReviews.TryGetValue(existingReviewId, out var existingReview))
                {
                    if (options.UpdateMode == DataSyncUpdateMode.CreateOnly || existingReview.Review.IsAnonymized)
                    {
                        result.ItemsSkipped++;
                        continue;
                    }

                    var update = ReadUpdate(row, rowsByReview.GetValueOrDefault(existingReviewId) ?? [row], existingReview, lookups, plan);
                    if (update.HasUnclearStatus)
                    {
                        result.Issues.Add(issueFactory.Create(run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                            "review_status_unclear", $"Row {rowNumber}: {UnclearStatus}", rowNumber: rowNumber, field: "Status"));
                    }

                    if (update.UnknownProduct != null)
                    {
                        result.Issues.Add(issueFactory.Create(run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                            "unmatched_review_product",
                            $"No matching product found for '{update.UnknownProduct}'. The review stays with its current product.",
                            rowNumber: rowNumber, entityKey: update.UnknownProduct, field: "ProductHandle"));
                    }

                    if (update.PictureUrls is { Count: > 0 } newUrls)
                    {
                        // Photos the review already has keep their stored file. Only new addresses are downloaded.
                        var known = photoService.ParsePhotosJson(existingReview.Review.PhotosJson);
                        List<ReviewPhotoDescriptor> photos = [.. known.Where(p => string.IsNullOrWhiteSpace(p.Url))];
                        var hasFailedDownload = false;
                        foreach (var url in newUrls)
                        {
                            if (known.FirstOrDefault(p => string.Equals(p.Url, url, StringComparison.Ordinal)) is { } kept)
                            {
                                photos.Add(kept);
                            }
                            else
                            {
                                var imported = await ImportPhotosAsync(
                                    [url], existingReview.Review.AuthorName, existingReview.ProductHandle, existingReview.Review.ProductRootId, row);
                                hasFailedDownload |= imported.Count == 0;
                                // An earlier import of the file may have downloaded it already
                                photos.AddRange(imported
                                    .Select(i => known.FirstOrDefault(p => i.MediaKey.HasValue && p.MediaKey == i.MediaKey) ?? i)
                                    .Where(i => !photos.Contains(i)));
                            }
                        }

                        if (hasFailedDownload)
                        {
                            photos.AddRange(known.Except(photos));
                        }

                        var photosJson = photoService.SerializePhotos(photos);
                        update = update with { PhotosJson = photosJson == photoService.SerializePhotos(known) ? null : photosJson };
                    }

                    updates.Add(update);
                    continue;
                }

                if (GetNewReviewKey(row, lookups) is { } newKey && repeatedRows.TryGetValue(newKey, out var sameReview))
                {
                    row = FillBlanksFrom(row, sameReview, context.TargetToSourceMap);
                }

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

                var variantSummary = ReviewPhotoService.SanitizePlainText(row.Get("VariantSummary"), 300);
                var (productRootId, productId, variantName) = ResolveProduct(row, lookups);
                if (string.IsNullOrWhiteSpace(variantSummary) && !string.IsNullOrWhiteSpace(variantName))
                {
                    variantSummary = variantName;
                }

                if (!productRootId.HasValue)
                {
                    result.Issues.Add(issueFactory.Create(
                        run.Id,
                        DataSyncIssueSeverity.Warning,
                        DataSyncStage.Import,
                        "unmatched_review_product",
                        $"No matching product found for handle '{row.Get("ProductHandle")}', SKU '{row.Get("ProductSku")}', or product ID '{row.Get("ExternalProductId")}'.",
                        rowNumber: rowNumber,
                        entityKey: row.Get("ProductHandle") ?? row.Get("ProductSku") ?? row.Get("ExternalProductId"),
                        field: "ProductHandle"));
                    result.ItemsSkipped++;
                    continue;
                }

                var authorEmail = row.Get("AuthorEmail")?.Trim();
                var normalizedEmail = string.IsNullOrWhiteSpace(authorEmail) ? null : authorEmail.ToLowerInvariant();
                var location = ReviewPhotoService.SanitizePlainText(row.Get("ReviewerLocation"), 150);
                var reviewedAtUtc = row.GetDateTimeUtc("DateReviewedUtc");
                var rawReply = ReviewPhotoService.SanitizePlainText(row.Get("MerchantReply"), 4000);
                var replyDateUtc = row.GetDateTimeUtc("MerchantReplyDateUtc");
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
                    if (lookups.EmailToCustomerId.TryGetValue(normalizedEmail, out var cid))
                    {
                        customerId = cid;
                    }

                    if (lookups.PurchaseLookup.TryGetValue((normalizedEmail, productRootId.Value), out var purchase))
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

                var externalReviewId = GetExternalReviewId(row) ?? BuildReviewKey(row, productRootId.Value, rawBody, authorName, ratingVal.Value);

                // Localize review photos outside DB scope (SSRF-safe via IDataSyncMediaService)
                var photoDescriptors = await ImportPhotosAsync(
                    SplitPictureUrls(row.Get("PictureUrls")).Take(10).ToList(), authorName, row.Get("ProductHandle"), productRootId.Value, row);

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
                    DateReviewedUtc: reviewedAtUtc ?? DateTime.UtcNow));
            }

            if (preparedBatch.Count > 0 || updates.Any(u => u.HasChanges))
            {
                await SaveBatchAsync(preparedBatch, async db =>
                {
                    var changedIds = updates.Where(u => u.HasChanges).Select(u => u.ReviewId).Distinct().ToList();
                    var changedReviews = db.ProductReviews
                        .ApplyStoreScope(storeContext, r => r.StoreId)
                        .Where(r => changedIds.Contains(r.Id) && !r.IsAnonymized);
                    var current = await changedReviews.Select(r => new { r.CustomerId, r.ProductRootId }).ToListAsync(ct);
                    var links = await ReviewLinks.LoadAsync(
                        db,
                        [.. preparedBatch.Select(r => r.CustomerId), .. updates.Select(u => u.CustomerId), .. current.Select(r => r.CustomerId)],
                        [.. preparedBatch.Select(r => r.InvoiceId), .. updates.Select(u => u.InvoiceId)],
                        [.. preparedBatch.Select(r => r.ProductRootId), .. updates.Select(u => u.ProductRootId), .. current.Select(r => r.ProductRootId)],
                        isDefaultStore ? targetStoreId : null,
                        ct);
                    // Read after the locks: deleting a product deletes its reviews too
                    var tracked = await changedReviews.ToDictionaryAsync(r => r.Id, ct);
                    List<(ProductReview Review, DataSyncRunRecord Record, int RowNumber, bool IsNew)> unsaved = [];

                    foreach (var changed in updates.Where(u => u.HasChanges))
                    {
                        if (!tracked.TryGetValue(changed.ReviewId, out var review))
                        {
                            result.ItemsSkipped++;
                            result.ItemsUpdated--;
                            result.Issues.Add(issueFactory.Create(run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import, "review_deleted",
                                $"Row {changed.RowNumber}: the review was deleted or erased during the import, so the row was not imported.",
                                rowNumber: changed.RowNumber, field: "ExternalReviewId"));
                            continue;
                        }

                        var update = changed.WithLinks(links);
                        if (changed.ProductRootId.HasValue && !update.ProductRootId.HasValue)
                        {
                            AddDeletedProduct(changed.RowNumber, "The review stays with its current product.");
                        }

                        var customerId = update.CustomerId ?? review.CustomerId;
                        var productRootId = update.ProductRootId ?? review.ProductRootId;
                        if (customerId != review.CustomerId || productRootId != review.ProductRootId)
                        {
                            if (links.TryTake(review.Id, review.StoreId, productRootId, customerId))
                            {
                                links.Leave(review);
                            }
                            else
                            {
                                // With a part of the row, the next import of the file would find another customer or product
                                result.ItemsUpdated--;
                                AddDuplicate(changed.RowNumber, review.ExternalReviewId);
                                continue;
                            }
                        }

                        if (!update.HasChanges)
                        {
                            continue;
                        }

                        update.ApplyTo(review);
                        review.DateUpdatedUtc = DateTime.UtcNow;

                        var updateRec = runRecordFactory.Create(run.Id, "ProductReview", review.Id, DataSyncRecordAction.Updated, review.ExternalReviewId);
                        if (runPersistedInDb)
                        {
                            db.DataSyncRunRecords.Add(updateRec);
                        }

                        unsaved.Add((review, updateRec, changed.RowNumber, IsNew: false));
                        result.Records.Add(updateRec);
                        context.SharedRecords.Add(updateRec);
                    }

                    foreach (var item in preparedBatch)
                    {
                        try
                        {
                            if (!links.HasProduct(item.ProductRootId))
                            {
                                result.ItemsSkipped++;
                                AddDeletedProduct(item.RowNumber, "The row was not imported.");
                                continue;
                            }

                            var customerId = links.KeepCustomer(item.CustomerId);
                            var invoiceId = links.KeepInvoice(item.InvoiceId);

                            // The same review twice in one file
                            if (!lookups.ExistingByExternalId.TryAdd(item.ExternalReviewId, Guid.Empty))
                            {
                                if (repeatedRows.GetValueOrDefault(item.ExternalReviewId) is { } repeated && HasOtherValues(repeated))
                                {
                                    result.Issues.Add(issueFactory.Create(run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                                        "review_repeated",
                                        $"Rows {string.Join(", ", repeated.Select(r => r.RowNumber))} are about the same review, so it was imported once. Where the rows are different, the first one was used.",
                                        rowNumber: item.RowNumber, entityKey: item.ExternalReviewId, field: "ExternalReviewId"));
                                }

                                result.ItemsSkipped++;
                                continue;
                            }

                            var created = reviewFactory.CreateReview(
                                productRootId: item.ProductRootId,
                                authorName: item.AuthorName,
                                rating: item.Rating,
                                body: item.Body,
                                storeId: targetStoreId,
                                productId: item.ProductId,
                                customerId: customerId,
                                invoiceId: invoiceId,
                                orderId: invoiceId == null ? null : item.OrderId,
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

                            if (!links.TryTake(created.Id, targetStoreId, item.ProductRootId, customerId))
                            {
                                lookups.ExistingByExternalId.Remove(item.ExternalReviewId);
                                AddDuplicate(item.RowNumber, item.ExternalReviewId);
                                continue;
                            }

                            db.ProductReviews.Add(created);
                            lookups.ExistingByExternalId[item.ExternalReviewId] = created.Id;
                            lookups.ExistingIds.Add(created.Id);
                            if (repeatedRows.TryGetValue(item.ExternalReviewId, out var rowsOfReview))
                            {
                                rowsByReview[created.Id] = rowsOfReview;
                            }

                            result.ItemsCreated++;

                            var createRec = runRecordFactory.Create(run.Id, "ProductReview", created.Id, DataSyncRecordAction.Created, item.ExternalReviewId);
                            if (runPersistedInDb)
                            {
                                db.DataSyncRunRecords.Add(createRec);
                            }

                            unsaved.Add((created, createRec, item.RowNumber, IsNew: true));
                            result.Records.Add(createRec);
                            context.SharedRecords.Add(createRec);
                        }
                        catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, ct))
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

                    while (true)
                    {
                        try
                        {
                            await db.SaveChangesAsync(ct);
                            return true;
                        }
                        catch (DbUpdateException ex) when (ReviewService.IsCustomerReviewUniqueConstraintViolation(ex))
                        {
                            // The shop saved a review of the same customer and product a moment ago. That one stays.
                            var late = await ReviewLinks.FindLateDuplicatesAsync(db, [.. unsaved.Select(u => u.Review)], ct);
                            if (late.Count == 0)
                            {
                                throw;
                            }

                            foreach (var row in unsaved.Where(u => late.Contains(u.Review.Id)).ToList())
                            {
                                LeaveOut(db, row.Review, row.Record, row.IsNew);
                                AddDuplicate(row.RowNumber, row.Review.ExternalReviewId);
                                unsaved.Remove(row);
                            }
                        }
                    }
                });
            }

            result.ItemsUpdated += updates.Count;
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

        // On SQL Server, the deletion of another product can lock the import out for good (a deadlock). Nothing of the batch is
        // saved then, so what it had counted and remembered goes too, and it is saved again.
        Task SaveBatchAsync(List<PreparedReviewRow> newRows, Func<MerchelloDbContext, Task<bool>> save)
        {
            var (created, updated, skipped) = (result.ItemsCreated, result.ItemsUpdated, result.ItemsSkipped);
            var (issues, records, sharedRecords) = (result.Issues.Count, result.Records.Count, context.SharedRecords.Count);
            return TransientDatabaseRetry.ExecuteAsync(SaveOnceAsync, logger, "Saving imported reviews", ct, retriesSqliteLocks: false);

            async Task SaveOnceAsync()
            {
                try
                {
                    using var scope = efCoreScopeProvider.CreateScope();
                    await scope.ExecuteWriteWithContextAsync(save);
                    scope.Complete();
                }
                catch (Exception ex) when (TransientDatabaseRetry.IsSqlServerDeadlock(ex))
                {
                    var unsavedIds = result.Records.Skip(records).Select(r => r.EntityId).Append(Guid.Empty).ToHashSet();
                    foreach (var key in newRows.Select(r => r.ExternalReviewId))
                    {
                        if (lookups.ExistingByExternalId.TryGetValue(key, out var id) && unsavedIds.Contains(id))
                        {
                            lookups.ExistingByExternalId.Remove(key);
                            lookups.ExistingIds.Remove(id);
                            rowsByReview.Remove(id);
                        }
                    }

                    (result.ItemsCreated, result.ItemsUpdated, result.ItemsSkipped) = (created, updated, skipped);
                    result.Issues.RemoveRange(issues, result.Issues.Count - issues);
                    result.Records.RemoveRange(records, result.Records.Count - records);
                    context.SharedRecords.RemoveRange(sharedRecords, context.SharedRecords.Count - sharedRecords);
                    throw;
                }
            }
        }

        void AddDuplicate(int rowNumber, string? externalReviewId)
        {
            result.ItemsSkipped++;
            result.Issues.Add(issueFactory.Create(run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import, "duplicate_customer_review",
                $"Row {rowNumber}: this customer already has a review of this product, so the row was not imported. A customer can review a product once.",
                rowNumber: rowNumber, entityKey: externalReviewId, field: "ExternalReviewId"));
        }

        void AddDeletedProduct(int rowNumber, string consequence) =>
            result.Issues.Add(issueFactory.Create(run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import, "unmatched_review_product",
                $"Row {rowNumber}: the product was deleted during the import. {consequence}", rowNumber: rowNumber, field: "ProductHandle"));

        void LeaveOut(MerchelloDbContext db, ProductReview review, DataSyncRunRecord record, bool isNew)
        {
            db.Entry(review).State = EntityState.Detached;
            db.Entry(record).State = EntityState.Detached;
            result.Records.Remove(record);
            context.SharedRecords.Remove(record);
            if (!isNew)
            {
                result.ItemsUpdated--;
                return;
            }

            result.ItemsCreated--;
            lookups.ExistingIds.Remove(review.Id);
            rowsByReview.Remove(review.Id);
            if (review.ExternalReviewId != null)
            {
                lookups.ExistingByExternalId.Remove(review.ExternalReviewId);
            }
        }

        // Downloads photos outside any database scope (SSRF-safe via IDataSyncMediaService)
        async Task<List<ReviewPhotoDescriptor>> ImportPhotosAsync(
            List<string> pictureUrls, string authorName, string? handle, Guid productRootId, DataSyncMappedRow row)
        {
            List<ReviewPhotoDescriptor> photoDescriptors = [];
            if (pictureUrls.Count > 0)
            {
                var folderSlug = !string.IsNullOrWhiteSpace(handle)
                    ? NormalizeHandle(handle)
                    : productRootId.ToString("N")[..12];

                foreach (var picUrl in pictureUrls)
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
                                RowNumber = row.RowNumber,
                                ContinueOnFailure = options.ContinueOnImageFailure,
                                RemoveHiddenData = true,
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
                        catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, ct))
                        {
                            logger.LogWarning(ex, "Failed localizing review photo '{Url}' on row {Row}.", picUrl, row.RowNumber);
                            result.Issues.Add(issueFactory.Create(
                                run.Id,
                                DataSyncIssueSeverity.Warning,
                                DataSyncStage.Import,
                                "review_photo_download_failed",
                                $"Could not localize review photo '{picUrl}': {ex.Message}",
                                rowNumber: row.RowNumber,
                                entityKey: row.Get("ExternalReviewId"),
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

            return photoDescriptors;
        }
    }

    /// <summary>
    /// Preloads the product catalog, the customers and invoices used for verified-buyer matching, and the IDs of existing reviews.
    /// </summary>
    private async Task<ReviewLookups> LoadLookupsAsync(List<DataSyncMappedRow> mappedRows, CancellationToken ct)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        Dictionary<string, Guid> handleToRootId = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, (Guid ProductRootId, Guid ProductId, string? VariantName)> skuToProduct = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Guid> externalProductIdToRootId = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Guid> emailToCustomerId = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<(string Email, Guid ProductRootId), (Guid InvoiceId, Guid OrderId, Guid? CustomerId)> purchaseLookup = new();
        Dictionary<string, Guid> existingByExternalId = new(StringComparer.OrdinalIgnoreCase);
        HashSet<Guid> existingIds = [];

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            await readScope.ExecuteWithContextAsync<bool>(async db =>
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

                var existingReviews = await db.ProductReviews
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Select(r => new { r.Id, r.ExternalReviewId })
                    .ToListAsync(ct);

                foreach (var er in existingReviews)
                {
                    existingIds.Add(er.Id);
                    if (!string.IsNullOrWhiteSpace(er.ExternalReviewId))
                    {
                        existingByExternalId.TryAdd(er.ExternalReviewId.Trim(), er.Id);
                    }
                }

                return true;
            });
            readScope.Complete();
        }

        var lookups = new ReviewLookups(handleToRootId, skuToProduct, externalProductIdToRootId, emailToCustomerId, purchaseLookup, existingByExternalId, existingIds);
        var (found, unclear) = await FindReviewsWithoutIdAsync(mappedRows, lookups, ct);
        return lookups with { ExistingByContent = found, UnclearRows = unclear };
    }

    /// <summary>
    /// Finds the review of every row whose ID is blank by its product, author, date and text. Without this, a row of our own
    /// export would add the review a second time. Blank cells are not compared, but the text, or the author and the date, must be there.
    /// A row that could be an existing review with a blank ID, or fits several reviews equally well, is unclear.
    /// </summary>
    private async Task<(Dictionary<int, Guid> Found, HashSet<int> Unclear)> FindReviewsWithoutIdAsync(List<DataSyncMappedRow> rows, ReviewLookups lookups, CancellationToken ct)
    {
        Dictionary<int, List<(Guid Id, int Rating, string? Title)>> found = [];
        Dictionary<int, List<Guid>> similar = [];
        var rowsByProduct = rows
            .Where(r => GetExternalReviewId(r) == null)
            .Select(r => (
                Row: r,
                ResolveProduct(r, lookups).ProductRootId,
                Email: r.Get("AuthorEmail"),
                Name: r.Get("AuthorName") == null ? null : ReadAuthorName(r),
                Date: r.GetDateTimeUtc("DateReviewedUtc"),
                Rating: r.GetInt("Rating"),
                Body: ReviewPhotoService.SanitizePlainText(r.Get("Body"), 5000)))
            .Where(r => r.ProductRootId.HasValue && (r.Body.Length > 0 || r.Row.Get("Title") != null || (r.Date.HasValue && (r.Email ?? r.Name) != null)))
            .ToLookup(r => r.ProductRootId!.Value);
        if (rowsByProduct.Count == 0)
        {
            return ([], []);
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            // Read one by one, because a store can have more reviews than fit in memory
            var reviews = db.ProductReviews.AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => !r.IsAnonymized)
                .OrderBy(r => r.Id)
                .Select(r => new { r.Id, r.ProductRootId, r.AuthorName, r.AuthorEmail, r.DateReviewedUtc, r.Rating, r.Title, r.Body })
                .AsAsyncEnumerable();
            await foreach (var review in reviews.WithCancellation(ct))
            {
                foreach (var (row, _, email, name, date, rating, body) in rowsByProduct[review.ProductRootId])
                {
                    var isSameAuthor = email != null && !string.IsNullOrWhiteSpace(review.AuthorEmail)
                        ? string.Equals(email, review.AuthorEmail.Trim(), StringComparison.OrdinalIgnoreCase)
                        : name == null || string.Equals(name, review.AuthorName, StringComparison.OrdinalIgnoreCase);
                    if (!isSameAuthor || (date is { } reviewed && Math.Abs((reviewed - review.DateReviewedUtc).TotalSeconds) >= 1))
                    {
                        continue;
                    }

                    var hasAuthor = (email ?? name) != null;
                    var isSameText = body.Length > 0
                        ? DataSyncCellComparer.SameText(body, review.Body)
                        : (hasAuthor && date.HasValue) || (row.Get("Title") is { } title && DataSyncCellComparer.SameText(title, review.Title));
                    if (isSameText && (hasAuthor || date.HasValue || rating == review.Rating))
                    {
                        found.TryAdd(row.RowNumber, []);
                        found[row.RowNumber].Add((review.Id, review.Rating, review.Title));
                    }
                    else if (row.IsBlank("ExternalReviewId") && (body.Length == 0 || date.HasValue))
                    {
                        similar.TryAdd(row.RowNumber, []);
                        similar[row.RowNumber].Add(review.Id);
                    }
                }
            }

            return true;
        });
        scope.Complete();

        // One person can write the same text twice, so a review that another row names is the last choice
        var taken = rows.Where(r => GetExternalReviewId(r) != null).Select(r => FindExistingReviewId(r, lookups)).OfType<Guid>().ToHashSet();
        Dictionary<int, Guid> result = [];
        HashSet<int> unclear = [];
        foreach (var row in rows.Where(r => found.ContainsKey(r.RowNumber)))
        {
            var best = found[row.RowNumber]
                .GroupBy(r => (
                    IsTaken: taken.Contains(r.Id),
                    HasOtherTitle: row.HasColumn("Title") && !DataSyncCellComparer.SameText(row.Get("Title"), r.Title),
                    HasOtherRating: r.Rating != row.GetInt("Rating")))
                .OrderBy(g => g.Key)
                .First()
                .ToList();
            if (best.Count > 1)
            {
                unclear.Add(row.RowNumber);
                continue;
            }

            var id = best[0].Id;
            taken.Add(id);
            result[row.RowNumber] = id;
        }

        unclear.UnionWith(similar.Where(s => !found.ContainsKey(s.Key) && s.Value.Any(id => !taken.Contains(id))).Select(s => s.Key));
        return (result, unclear);
    }

    public async Task<DataSyncImportPlan> PlanImportAsync(
        PlanDataSyncImportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var plan = new DataSyncImportPlan { UpdateMode = parameters.Options.UpdateMode, WillCreateCount = 0, WillUpdateCount = 0, WillSkipCount = 0, NewImageCount = 0 };
        var rows = parameters.Document.Rows.Select(r => new DataSyncMappedRow(r, parameters.TargetToSourceMap)).ToList();
        if (rows.Count == 0)
        {
            return plan;
        }

        var lookups = await LoadLookupsAsync(rows, cancellationToken);
        var rowsByReview = GroupByReview(rows, lookups);
        List<int> unclearStatuses = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in rows.Chunk(BatchSize))
        {
            var existingReviews = await LoadExportItemsAsync(
                batch.Select(r => FindExistingReviewId(r, lookups)).OfType<Guid>().Distinct().ToList(), cancellationToken);
            foreach (var row in batch)
            {
                if (lookups.UnclearRows.Contains(row.RowNumber))
                {
                    plan.WillSkipCount++;
                    continue;
                }

                if (FindExistingReviewId(row, lookups) is { } id && existingReviews.TryGetValue(id, out var existing))
                {
                    if (parameters.Options.UpdateMode == DataSyncUpdateMode.CreateOnly || existing.Review.IsAnonymized)
                    {
                        plan.WillSkipCount++;
                        continue;
                    }

                    var update = ReadUpdate(row, rowsByReview.GetValueOrDefault(id) ?? [row], existing, lookups, plan);
                    if (update.HasUnclearStatus)
                    {
                        unclearStatuses.Add(row.RowNumber);
                    }

                    var knownUrls = photoService.ParsePhotosJson(existing.Review.PhotosJson).Select(p => p.Url).ToHashSet(StringComparer.Ordinal);
                    plan.NewImageCount += update.PictureUrls?.Count(u => !knownUrls.Contains(u)) ?? 0;
                    plan.WillUpdateCount++;
                    continue;
                }

                var body = ReviewPhotoService.SanitizePlainText(row.Get("Body") ?? row.Get("Title"), 5000);
                if (row.GetInt("Rating") is not (>= 1 and <= 5) || body.Length == 0 ||
                    ResolveProduct(row, lookups).ProductRootId is not { } rootId ||
                    !seen.Add(GetExternalReviewId(row) ?? BuildReviewKey(row, rootId, body, ReadAuthorName(row), row.GetInt("Rating")!.Value)))
                {
                    plan.WillSkipCount++;
                    continue;
                }

                plan.NewImageCount += Math.Min(10, SplitPictureUrls(row.Get("PictureUrls")).Count);
                plan.WillCreateCount++;
            }
        }

        if (unclearStatuses.Count > 0)
        {
            plan.AddWarning($"{unclearStatuses.Count} row(s) (row {string.Join(", ", unclearStatuses.Take(10))}): {UnclearStatus}");
        }

        if (lookups.UnclearRows.Count > 0)
        {
            plan.AddWarning($"{lookups.UnclearRows.Count} row(s) will be skipped (row {string.Join(", ", lookups.UnclearRows.Order().Take(10))}): {UnclearReview}");
        }

        return plan;
    }

    private static string? GetExternalReviewId(DataSyncMappedRow row) =>
        DataSyncHelpers.Truncate(row.Get("ExternalReviewId"), 200);

    /// <summary>
    /// The rows of each review that exists. A file can name one review twice.
    /// </summary>
    private static Dictionary<Guid, List<DataSyncMappedRow>> GroupByReview(IEnumerable<DataSyncMappedRow> rows, ReviewLookups lookups) =>
        rows.Select(r => (Row: r, Id: FindExistingReviewId(r, lookups)))
            .Where(r => r.Id.HasValue)
            .GroupBy(r => r.Id!.Value)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Row).ToList());

    /// <summary>
    /// The rows of each new review that has several, by the key that the review gets.
    /// </summary>
    private static Dictionary<string, List<DataSyncMappedRow>> FindRepeatedNewReviews(IEnumerable<DataSyncMappedRow> rows, ReviewLookups lookups) =>
        rows.Where(r => FindExistingReviewId(r, lookups) == null)
            .Select(r => (Row: r, Key: GetNewReviewKey(r, lookups)))
            .Where(r => r.Key != null)
            .GroupBy(r => r.Key!, r => r.Row, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

    private static string? GetNewReviewKey(DataSyncMappedRow row, ReviewLookups lookups)
    {
        if (GetExternalReviewId(row) is { } externalId)
        {
            return externalId;
        }

        var body = ReviewPhotoService.SanitizePlainText(row.Get("Body") ?? row.Get("Title"), 5000);
        return body.Length > 0 && row.GetInt("Rating") is { } rating && ResolveProduct(row, lookups).ProductRootId is { } rootId
            ? BuildReviewKey(row, rootId, body, ReadAuthorName(row), rating)
            : null;
    }

    /// <summary>
    /// The next import of the file reads all rows of the review, so the first one must do that too.
    /// </summary>
    private static DataSyncMappedRow FillBlanksFrom(DataSyncMappedRow row, List<DataSyncMappedRow> rowsOfReview, IReadOnlyDictionary<string, string> targetToSourceMap)
    {
        var values = new Dictionary<string, string?>(row.RawRow.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var (column, value) in rowsOfReview.SelectMany(r => r.RawRow.Values).Where(v => !string.IsNullOrWhiteSpace(v.Value)))
        {
            if (string.IsNullOrWhiteSpace(values.GetValueOrDefault(column)))
            {
                values[column] = value;
            }
        }

        return new DataSyncMappedRow(new DataSyncTableRow(row.RowNumber, values), targetToSourceMap);
    }

    private static bool HasOtherValues(List<DataSyncMappedRow> rows) => rows
        .SelectMany(r => r.RawRow.Values)
        .Where(v => !string.IsNullOrWhiteSpace(v.Value))
        .GroupBy(v => v.Key, v => DataSyncCellComparer.Normalize(v.Value), StringComparer.OrdinalIgnoreCase)
        .Any(g => g.Distinct().Count() > 1);

    /// <summary>
    /// Exports write the review's own ID for reviews that were written in Merchello, so that ID finds the review again.
    /// </summary>
    private static Guid? FindExistingReviewId(DataSyncMappedRow row, ReviewLookups lookups)
    {
        if (GetExternalReviewId(row) is { } externalId)
        {
            return lookups.ExistingByExternalId.TryGetValue(externalId, out var id)
                ? id
                : Guid.TryParse(externalId, out var ownId) && lookups.ExistingIds.Contains(ownId)
                    ? ownId
                    : null;
        }

        if (lookups.ExistingByContent.TryGetValue(row.RowNumber, out var sameReviewId))
        {
            return sameReviewId;
        }

        var body = ReviewPhotoService.SanitizePlainText(row.Get("Body") ?? row.Get("Title"), 5000);
        return row.GetInt("Rating") is { } rating &&
               ResolveProduct(row, lookups).ProductRootId is { } rootId &&
               lookups.ExistingByExternalId.TryGetValue(BuildReviewKey(row, rootId, body, ReadAuthorName(row), rating), out var knownId)
            ? knownId
            : null;
    }

    private static string ReadAuthorName(DataSyncMappedRow row) =>
        ReviewPhotoService.SanitizePlainText(row.Get("AuthorName"), 200) is { Length: > 0 } name ? name : "Verified Customer";

    /// <summary>
    /// A stable key for reviews from platforms that do not export an ID.
    /// </summary>
    private static string BuildReviewKey(DataSyncMappedRow row, Guid productRootId, string body, string authorName, int rating) =>
        ComputeDeterministicReviewKey(
            productRootId,
            row.Get("AuthorEmail")?.ToLowerInvariant() ?? authorName.ToLowerInvariant(),
            // Without a date the key must not depend on the moment of the import
            row.GetDateTimeUtc("DateReviewedUtc") ?? DateTime.UnixEpoch,
            rating,
            body);

    private static (Guid? ProductRootId, Guid? ProductId, string? VariantName) ResolveProduct(DataSyncMappedRow row, ReviewLookups lookups)
    {
        Guid? productRootId = null;
        Guid? productId = null;
        string? variantName = null;

        if (row.Get("ProductHandle") is { } handle && lookups.HandleToRootId.TryGetValue(NormalizeHandle(handle), out var rootByHandle))
        {
            productRootId = rootByHandle;
        }

        if (row.Get("ProductSku") is { } sku && lookups.SkuToProduct.TryGetValue(sku, out var skuMatch))
        {
            productRootId ??= skuMatch.ProductRootId;
            productId = skuMatch.ProductId;
            variantName = skuMatch.VariantName;
        }

        if (!productRootId.HasValue && row.Get("ExternalProductId") is { } externalId &&
            lookups.ExternalProductIdToRootId.TryGetValue(externalId, out var rootByExternalId))
        {
            productRootId = rootByExternalId;
        }

        return (productRootId, productId, variantName);
    }

    /// <summary>
    /// Works out what one row changes on a review that already exists. The preview and the import both use this.
    /// </summary>
    private ReviewRowUpdate ReadUpdate(
        DataSyncMappedRow row,
        IReadOnlyCollection<DataSyncMappedRow> rowsOfReview,
        ReviewExportItem current,
        ReviewLookups lookups,
        DataSyncImportPlan plan)
    {
        var review = current.Review;
        var exported = BuildExportRow(current);
        var changes = new DataSyncRowChanges(row, plan, review.Id, rowsOfReview);
        var (newStatus, hasUnclearStatus) = ReadStatus();
        var reply = Text("MerchantReply", review.MerchantReply, 4000);
        var hasReply = reply.IsChange ? reply.IsSet : review.MerchantReply != null;
        var hasReplyDate = row.Get("MerchantReplyDateUtc") != null;

        var update = new ReviewRowUpdate
        {
            ReviewId = review.Id,
            RowNumber = row.RowNumber,
            Rating = row.GetInt("Rating") is { } rating && rating is >= 1 and <= 5 && rating != review.Rating && !changes.IsContradicted("Rating", r => r.GetInt("Rating")) ? rating : null,
            AuthorName = Required("AuthorName", review.AuthorName, 200),
            Body = Required("Body", review.Body, 5000),
            Title = Text("Title", review.Title, 200),
            AuthorEmail = changes.Text("AuthorEmail", review.AuthorEmail, 320),
            ReviewerLocation = Text("ReviewerLocation", review.ReviewerLocation, 150),
            // A new review gets its variant from the SKU when the cell is blank, so a blank cell does not remove that again
            VariantSummary = row.Get("VariantSummary") == null && DataSyncCellComparer.SameText(ResolveProduct(row, lookups).VariantName, review.VariantSummary)
                ? default
                : Text("VariantSummary", review.VariantSummary, 300),
            MerchantReply = reply,
            // A reply always has a date, which goes with the reply
            MerchantReplyDateUtc = hasReply == hasReplyDate ? changes.Date("MerchantReplyDateUtc", review.MerchantReplyDateUtc) : default,
            DateReviewedUtc = row.Get("DateReviewedUtc") == null ? null : changes.Date("DateReviewedUtc", review.DateReviewedUtc).Value,
            Status = newStatus,
            HasUnclearStatus = hasUnclearStatus,
            // A purchase match or an earlier import may have verified the buyer. An import never takes that away.
            IsVerifiedBuyer = !review.IsVerifiedBuyer && IsVerifiedSignal(row.Get("IsVerifiedBuyer"), null) && !changes.IsContradicted("IsVerifiedBuyer") ? true : null
        };

        // A review imported before its order gets its verified badge when it is imported again, unless the file says "false"
        var canVerifyLater = !review.IsVerifiedBuyer && review.InvoiceId == null && review.ExternalReviewId != null &&
                             row.Get("IsVerifiedBuyer") == null;
        var email = update.AuthorEmail.IsSet ? update.AuthorEmail.Value : canVerifyLater ? review.AuthorEmail : null;
        if (email != null)
        {
            var normalizedEmail = email.ToLowerInvariant();
            update = update with
            {
                CustomerId = lookups.EmailToCustomerId.TryGetValue(normalizedEmail, out var customerId) ? customerId : null
            };
            if (lookups.PurchaseLookup.TryGetValue((normalizedEmail, review.ProductRootId), out var purchase))
            {
                update = update with
                {
                    IsVerifiedBuyer = true,
                    InvoiceId = purchase.InvoiceId,
                    OrderId = purchase.OrderId,
                    CustomerId = update.CustomerId ?? purchase.CustomerId
                };
            }
        }

        return ReadPhotos(ReadProduct(update));

        // Reviews are stored as plain text, so a cell that only differs in markup is not a change
        DataSyncCellChange<string> Text(string field, string? value, int maxLength)
        {
            var change = changes.Text(field, value);
            var clean = change.IsSet ? ReviewPhotoService.SanitizePlainText(change.Value, maxLength) : null;
            return change.IsSet && (clean!.Length == 0 || DataSyncCellComparer.SameText(clean, value)) ? default : change with { Value = clean };
        }

        string? Required(string field, string value, int maxLength) =>
            row.Get(field) == null ? null : Text(field, value, maxLength).Value;

        (ReviewStatus? Status, bool IsUnclear) ReadStatus()
        {
            // Only a cell that no longer says what the export wrote is an instruction to change the status. What it changes to
            // depends on both cells, as for a new review. With the changed cell alone, a second import would read the other one.
            var curated = ChangedCell("Curated", "curated");
            var status = ChangedCell("Status", "status");
            if ((curated ?? status) == null || changes.IsContradicted("Curated") || changes.IsContradicted("Status"))
            {
                return default;
            }

            var resolved = ResolveReviewStatus(row.Get("Curated"), row.Get("Status"));
            return resolved != review.Status
                ? (resolved, false)
                : (null, (curated != null && ResolveReviewStatus(curated, null) != resolved) || (status != null && ResolveReviewStatus(null, status) != resolved));
        }

        string? ChangedCell(string field, string exportHeader) =>
            row.Get(field) is { } cell && !string.Equals(cell, exported[exportHeader], StringComparison.OrdinalIgnoreCase) ? cell : null;

        ReviewRowUpdate ReadProduct(ReviewRowUpdate result)
        {
            var handle = row.Get("ProductHandle");
            var sku = row.Get("ProductSku");
            var isSameHandle = handle == null || NormalizeHandle(handle) == NormalizeHandle(current.ProductHandle);
            var isSameSku = sku == null ||
                            DataSyncCellComparer.SameText(sku, current.ProductSku) ||
                            DataSyncCellComparer.SameText(sku, current.DefaultSku);
            if ((isSameHandle && isSameSku) || changes.IsContradicted("ProductHandle", r => NormalizeHandle(r.Get("ProductHandle"))) || changes.IsContradicted("ProductSku"))
            {
                return result;
            }

            var (rootId, productId, _) = ResolveProduct(row, lookups);
            return rootId == null
                ? result with { UnknownProduct = handle ?? sku }
                : rootId != review.ProductRootId
                    ? result with { ProductRootId = rootId, ProductId = productId }
                    : isSameSku || productId == review.ProductId
                        ? result
                        : result with { ProductId = productId };
        }

        ReviewRowUpdate ReadPhotos(ReviewRowUpdate result)
        {
            var change = changes.Text("PictureUrls", exported["picture_urls"]);
            return change.Kind switch
            {
                DataSyncCellChangeKind.Clear => result with { ClearPhotos = true },
                DataSyncCellChangeKind.Set => result with
                {
                    PictureUrls = WithUnlistedPhotos(change.Value!
                        .Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(FindDownloadedPhoto)
                        .Distinct(StringComparer.Ordinal)
                        .Where(u => IsKnownPhoto(u) || SplitPictureUrls(u).Count > 0)
                        .Take(10)
                        .ToList())
                },
                _ => result
            };
        }

        // A picture that the cell does not list any more stays until a person confirmed that it goes
        List<string> WithUnlistedPhotos(List<string> urls) =>
        [
            .. photoService.ParsePhotosJson(review.PhotosJson)
                .Select(p => p.Url)
                .OfType<string>()
                .Where(u => u.Length > 0 && !urls.Contains(u, StringComparer.Ordinal) && !plan.TryRemove(DataSyncRemovalKind.Picture, review.Id, u, u)),
            .. urls
        ];

        // The address that an earlier import downloaded a picture from stands for that picture
        string FindDownloadedPhoto(string url) =>
            IsKnownPhoto(url) ? url : photoService.ParsePhotosJson(review.PhotosJson).FirstOrDefault(p => DataSyncMediaService.IsImportedFrom(p.Url, url))?.Url ?? url;

        bool IsKnownPhoto(string url) =>
            photoService.ParsePhotosJson(review.PhotosJson).Any(p => string.Equals(p.Url, url, StringComparison.Ordinal));
    }

    private async Task<Dictionary<Guid, ReviewExportItem>> LoadExportItemsAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
            await SelectExportItems(db.ProductReviews
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => ids.Contains(r.Id)))
                .ToListAsync(ct));
        scope.Complete();
        return items.ToDictionary(i => i.Review.Id);
    }

    private static IQueryable<ReviewExportItem> SelectExportItems(IQueryable<ProductReview> query) =>
        query.Select(r => new ReviewExportItem(
            r,
            r.ProductRoot != null ? r.ProductRoot.RootUrl : null,
            r.ProductRoot != null
                ? r.ProductRoot.Products.OrderByDescending(p => p.Default).Select(p => p.Sku).FirstOrDefault()
                : null,
            r.ProductRoot != null && r.ProductId != null
                ? r.ProductRoot.Products.Where(p => p.Id == r.ProductId).Select(p => p.Sku).FirstOrDefault()
                : null));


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

                return await SelectExportItems(query.Take(ExportBatchSize)).ToListAsync(ct);
            });
            scope.Complete();

            if (page.Count == 0)
            {
                break;
            }

            foreach (var item in page)
            {
                yield return BuildExportRow(item);
                lastId = item.Review.Id;
            }

            if (page.Count < ExportBatchSize)
            {
                break;
            }
        }
    }

    private Dictionary<string, string?> BuildExportRow(ReviewExportItem item)
    {
        var r = item.Review;
        var photoUrls = photoService.ParsePhotosJson(r.PhotosJson)
            .Select(p => p.Url)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToList();

        return new Dictionary<string, string?>
        {
            ["product_handle"] = NormalizeHandle(item.ProductHandle),
            ["sku"] = item.ProductSku ?? item.DefaultSku,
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

    public static DateTime? ParseReviewDateUtc(string? raw) => DataSyncMappedRow.ParseDateTimeUtc(raw);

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

    private sealed record ReviewExportItem(ProductReview Review, string? ProductHandle, string? DefaultSku, string? ProductSku);

    private sealed record ReviewLookups(
        Dictionary<string, Guid> HandleToRootId,
        Dictionary<string, (Guid ProductRootId, Guid ProductId, string? VariantName)> SkuToProduct,
        Dictionary<string, Guid> ExternalProductIdToRootId,
        Dictionary<string, Guid> EmailToCustomerId,
        Dictionary<(string Email, Guid ProductRootId), (Guid InvoiceId, Guid OrderId, Guid? CustomerId)> PurchaseLookup,
        Dictionary<string, Guid> ExistingByExternalId,
        HashSet<Guid> ExistingIds)
    {
        /// <summary>
        /// The reviews of rows without a review ID, by row number.
        /// </summary>
        public IReadOnlyDictionary<int, Guid> ExistingByContent { get; init; } = new Dictionary<int, Guid>();

        /// <summary>
        /// The row numbers without a review ID that do not say which review they are about.
        /// </summary>
        public IReadOnlySet<int> UnclearRows { get; init; } = new HashSet<int>();
    }

    private sealed record ReviewRowUpdate
    {
        public required Guid ReviewId { get; init; }
        public required int RowNumber { get; init; }
        public Guid? ProductRootId { get; init; }
        public Guid? ProductId { get; init; }
        public string? UnknownProduct { get; init; }
        public bool HasUnclearStatus { get; init; }
        public int? Rating { get; init; }
        public string? AuthorName { get; init; }
        public string? Body { get; init; }
        public DataSyncCellChange<string> Title { get; init; }
        public DataSyncCellChange<string> AuthorEmail { get; init; }
        public DataSyncCellChange<string> ReviewerLocation { get; init; }
        public DataSyncCellChange<string> VariantSummary { get; init; }
        public DataSyncCellChange<string> MerchantReply { get; init; }
        public DataSyncCellChange<DateTime?> MerchantReplyDateUtc { get; init; }
        public DateTime? DateReviewedUtc { get; init; }
        public ReviewStatus? Status { get; init; }
        public bool? IsVerifiedBuyer { get; init; }
        public Guid? CustomerId { get; init; }
        public Guid? InvoiceId { get; init; }
        public Guid? OrderId { get; init; }
        public List<string>? PictureUrls { get; init; }
        public string? PhotosJson { get; init; }
        public bool ClearPhotos { get; init; }

        public bool HasChanges =>
            ProductRootId.HasValue || ProductId.HasValue || Rating.HasValue || AuthorName != null || Body != null ||
            Title.IsChange || AuthorEmail.IsChange || ReviewerLocation.IsChange || VariantSummary.IsChange ||
            MerchantReply.IsChange || MerchantReplyDateUtc.IsChange || DateReviewedUtc.HasValue || Status.HasValue ||
            IsVerifiedBuyer.HasValue || PhotosJson != null || ClearPhotos;

        /// <summary>
        /// Without the product, customer and order that were deleted since the file was read.
        /// </summary>
        public ReviewRowUpdate WithLinks(ReviewLinks links)
        {
            var invoiceId = links.KeepInvoice(InvoiceId);
            var hasProduct = ProductRootId is not { } productRootId || links.HasProduct(productRootId);
            return this with
            {
                ProductRootId = hasProduct ? ProductRootId : null,
                ProductId = hasProduct ? ProductId : null,
                CustomerId = links.KeepCustomer(CustomerId),
                InvoiceId = invoiceId,
                OrderId = invoiceId == null ? null : OrderId
            };
        }

        public void ApplyTo(ProductReview review)
        {
            if (ProductRootId.HasValue)
            {
                review.ProductRootId = ProductRootId.Value;
                review.ProductId = ProductId;
            }

            review.ProductId = ProductId ?? review.ProductId;
            review.Rating = Rating ?? review.Rating;
            review.AuthorName = AuthorName ?? review.AuthorName;
            review.Body = Body ?? review.Body;
            review.Title = Title.Or(review.Title);
            review.AuthorEmail = AuthorEmail.Or(review.AuthorEmail);
            review.ReviewerLocation = ReviewerLocation.Or(review.ReviewerLocation);
            review.VariantSummary = VariantSummary.Or(review.VariantSummary);
            review.MerchantReply = MerchantReply.Or(review.MerchantReply);
            review.MerchantReplyDateUtc = MerchantReply.IsClear
                ? null
                : MerchantReplyDateUtc.Or(review.MerchantReplyDateUtc ?? (MerchantReply.IsSet ? DateTime.UtcNow : null));
            review.DateReviewedUtc = DateReviewedUtc ?? review.DateReviewedUtc;
            review.Status = Status ?? review.Status;
            review.IsVerifiedBuyer = IsVerifiedBuyer ?? review.IsVerifiedBuyer;
            review.CustomerId = CustomerId ?? review.CustomerId;
            review.InvoiceId = InvoiceId ?? review.InvoiceId;
            review.OrderId = OrderId ?? review.OrderId;
            review.PhotosJson = ClearPhotos ? null : PhotosJson ?? review.PhotosJson;
        }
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
