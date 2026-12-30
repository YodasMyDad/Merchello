using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Factories;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DigitalProducts.Services;

/// <summary>
/// Service for managing digital product downloads.
/// </summary>
public class DigitalProductService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInvoiceService invoiceService,
    IProductService productService,
    IMediaService mediaService,
    DownloadLinkFactory factory,
    IOptions<MerchelloSettings> settings,
    ILogger<DigitalProductService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IPaymentService? paymentService = null) : IDigitalProductService
{
    private const string OrderUnderReviewMessage =
        "This order is being reviewed. Your download will be available when the review is finished.";

    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private static readonly ConcurrentDictionary<Guid, InvoiceLockEntry> InvoiceLocks = new();
    private static readonly Lock InvoiceLockTableGuard = new();

    private sealed class InvoiceLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class InvoiceLockLease(Guid invoiceId, InvoiceLockEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ReleaseInvoiceLockReference(invoiceId, entry, releaseSemaphore: true);
            }
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<List<DownloadLink>>> CreateDownloadLinksAsync(
        CreateDownloadLinksParameters parameters,
        CancellationToken ct = default)
    {
        var statusResult = await CreateDownloadLinksWithStatusAsync(parameters, ct);
        var result = new CrudResult<List<DownloadLink>>
        {
            ResultObject = statusResult.ResultObject?.Links,
            Messages = statusResult.Messages
        };
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<CreateDownloadLinksResult>> CreateDownloadLinksWithStatusAsync(
        CreateDownloadLinksParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CreateDownloadLinksResult>();

        using var invoiceLock = await AcquireInvoiceLockAsync(parameters.InvoiceId, ct);

        Guid? invoiceStoreId = null;
        if (storeContext != null)
        {
            using var storeLookupScope = efCoreScopeProvider.CreateScope();
            invoiceStoreId = await storeLookupScope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .Where(i => i.Id == parameters.InvoiceId)
                    .Select(i => i.StoreId)
                    .FirstOrDefaultAsync(ct));
            storeLookupScope.Complete();
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoiceStoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        // Load existing links so we can diff per-(LineItemId, MediaId) and create links for any newly
        // added digital items (e.g., post-purchase upsells or invoice edits) without duplicating existing links.
        // Orders under review get theirs when the hold ends.
        List<DownloadLink> existingLinks;
        HashSet<Guid> ordersUnderReview;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (existingLinks, ordersUnderReview) = await readScope.ExecuteWithContextAsync(async db =>
                (await db.DownloadLinks
                    .AsNoTracking()
                    .Where(l => l.InvoiceId == parameters.InvoiceId)
                    .ToListAsync(ct),
                 await GetOrdersUnderReviewAsync(db, parameters.InvoiceId, ct)));
            readScope.Complete();
        }

        var buildResult = await BuildDownloadLinksForInvoiceAsync(
            parameters.InvoiceId,
            parameters.ExpiryDaysOverride,
            existingLinks,
            replaceExisting: false,
            ordersUnderReview,
            ct);

        if (!buildResult.Success || buildResult.ResultObject == null)
        {
            result.Messages = buildResult.Messages;
            return result;
        }

        var newLinks = buildResult.ResultObject;
        if (parameters.OnlyLinesWithoutLinks)
        {
            newLinks.RemoveAll(link => existingLinks.Any(existing => existing.LineItemId == link.LineItemId));
        }

        if (newLinks.Count == 0)
        {
            if (existingLinks.Count > 0)
            {
                var configError = await ValidateConfigurationAsync(ct);
                if (configError != null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        ResultMessageType = ResultMessageType.Error,
                        Message = configError
                    });
                    return result;
                }

                await PopulateDownloadUrlsAsync(existingLinks, ct);
                result.ResultObject = new CreateDownloadLinksResult
                {
                    Links = existingLinks,
                    CreatedNewLinks = false
                };
                result.Messages.Add(new ResultMessage
                {
                    ResultMessageType = ResultMessageType.Success,
                    Message = "Download links already exist"
                });
                return result;
            }

            result.ResultObject = new CreateDownloadLinksResult
            {
                Links = [],
                CreatedNewLinks = false
            };
            return result;
        }

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await db.DownloadLinks.AddRangeAsync(newLinks, ct);
                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }

        List<DownloadLink> allLinks = existingLinks.Count > 0
            ? [.. existingLinks, .. newLinks]
            : newLinks;

        await PopulateDownloadUrlsAsync(allLinks, ct);
        result.ResultObject = new CreateDownloadLinksResult
        {
            Links = allLinks,
            CreatedNewLinks = true
        };
        result.Messages.Add(new ResultMessage
        {
            ResultMessageType = ResultMessageType.Success,
            Message = $"Created {newLinks.Count} download link(s)"
        });

        return result;
    }

    /// <inheritdoc />
    public async Task<int> DeleteLinksOfRemovedLinesAsync(Guid invoiceId, CancellationToken ct = default)
    {
        using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, ct);

        // Most changes to an order remove no download, and then nothing is locked for writing
        List<Guid> linkIds;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            linkIds = await readScope.ExecuteWithContextAsync(async db => await db.DownloadLinks
                .Where(l => l.InvoiceId == invoiceId &&
                            !db.Orders.Any(o => o.InvoiceId == invoiceId && o.LineItems!.Any(li => li.Id == l.LineItemId)))
                .Select(l => l.Id)
                .ToListAsync(ct));
            readScope.Complete();
        }

        if (linkIds.Count == 0)
        {
            return 0;
        }

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.DownloadLinks.RemoveRange(await db.DownloadLinks.Where(l => linkIds.Contains(l.Id)).ToListAsync(ct));
                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }

        logger.LogInformation(
            "Deleted {Count} download link(s) of invoice {InvoiceId}, because their lines were removed", linkIds.Count, invoiceId);
        return linkIds.Count;
    }

    /// <inheritdoc />
    public async Task<CrudResult<DownloadLink>> ValidateDownloadTokenAsync(
        ValidateDownloadTokenParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<DownloadLink>();
        const string invalidTokenMessage = "Invalid download token";

        if (string.IsNullOrWhiteSpace(parameters.Token))
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = invalidTokenMessage
            });
            return result;
        }

        // Parse link ID from token
        var parts = parameters.Token.Split('-', 2);
        if (parts.Length != 2 || !Guid.TryParse(parts[0], out var linkId))
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = invalidTokenMessage
            });
            return result;
        }

        // Load the download link alongside its owning invoice + payments and subscription entitlement state
        DownloadLink? link;
        Invoice? owningInvoice = null;
        var isRevokedBySubscription = false;
        var isUnderReview = false;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (link, owningInvoice, isRevokedBySubscription, isUnderReview) = await scope.ExecuteWithContextAsync(async db =>
            {
                var foundLink = await db.DownloadLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Id == linkId, ct);
                if (foundLink == null)
                {
                    return ((DownloadLink?)null, (Invoice?)null, false, false);
                }

                var inv = await db.Invoices
                    .AsNoTracking()
                    .Include(i => i.Payments)
                    .FirstOrDefaultAsync(i => i.Id == foundLink.InvoiceId, ct);

                var revokedSubIds = await GetRevokedSubscriptionDownloadLinkIdsAsync(
                    db,
                    [(foundLink.Id, foundLink.InvoiceId, foundLink.LineItemId)],
                    ct);

                return (
                    foundLink,
                    inv,
                    revokedSubIds.Contains(foundLink.Id),
                    await IsUnderReviewAsync(db, foundLink.InvoiceId, foundLink.LineItemId, ct));
            });
            scope.Complete();
        }

        if (link == null)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = invalidTokenMessage
            });
            return result;
        }

        // Validate HMAC signature (fails closed if secret is unconfigured or < 32 chars)
        if (!ValidateTokenSignature(link, parameters.Token))
        {
            logger.LogWarning("Invalid token signature for download link {LinkId}", linkId);
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = invalidTokenMessage
            });
            return result;
        }

        // Revoke access if the owning invoice has been deleted, cancelled, or fully refunded
        if (IsInvoiceDownloadRevoked(owningInvoice))
        {
            logger.LogWarning(
                "Blocked download access for link {LinkId}: invoice {InvoiceId} is cancelled, deleted, or refunded.",
                linkId, link.InvoiceId);
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Download access has been revoked because the order was cancelled or refunded"
            });
            return result;
        }

        // Revoke access if the linked digital subscription is no longer entitled (cancelled, ended, paused, or unpaid)
        if (isRevokedBySubscription)
        {
            logger.LogWarning(
                "Blocked download access for link {LinkId}: linked subscription on invoice {InvoiceId} is no longer active.",
                linkId, link.InvoiceId);
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Download access has been revoked because the associated subscription is no longer active"
            });
            return result;
        }

        // Enforce customer ownership for account-bound download links.
        if (link.CustomerId != Guid.Empty)
        {
            if (!parameters.CustomerId.HasValue)
            {
                logger.LogWarning("Anonymous access attempt for customer-bound download link {LinkId}", linkId);
                result.Messages.Add(new ResultMessage
                {
                    ResultMessageType = ResultMessageType.Error,
                    Message = invalidTokenMessage
                });
                return result;
            }

            if (link.CustomerId != parameters.CustomerId.Value)
            {
                logger.LogWarning(
                    "Customer {CustomerId} attempted to access download link {LinkId} belonging to {OwnerCustomerId}",
                    parameters.CustomerId, linkId, link.CustomerId);
                result.Messages.Add(new ResultMessage
                {
                    ResultMessageType = ResultMessageType.Error,
                    Message = invalidTokenMessage
                });
                return result;
            }
        }

        // Before the expiry and limit checks: the shopper should hear about the review, not that the link is used up.
        if (isUnderReview)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = OrderUnderReviewMessage
            });
            return result;
        }

        // Check if expired
        if (link.ExpiresUtc.HasValue && link.ExpiresUtc < DateTime.UtcNow)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Download link has expired"
            });
            return result;
        }

        // Check download limit
        if (link.MaxDownloads.HasValue && link.DownloadCount >= link.MaxDownloads)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Download limit reached"
            });
            return result;
        }

        await PopulateDownloadUrlsAsync([link], ct);
        result.ResultObject = link;
        result.Messages.Add(new ResultMessage
        {
            ResultMessageType = ResultMessageType.Success,
            Message = "Token validated"
        });

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> RecordDownloadAsync(Guid downloadLinkId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var now = DateTime.UtcNow;

        string? errorMessage;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            errorMessage = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var linkMeta = await db.DownloadLinks
                    .AsNoTracking()
                    .Where(l => l.Id == downloadLinkId)
                    .Select(l => new { l.Id, l.InvoiceId, l.LineItemId, l.ExpiresUtc, l.MaxDownloads, l.DownloadCount })
                    .FirstOrDefaultAsync(ct);

                if (linkMeta == null)
                {
                    return "Download link not found";
                }

                var owningInvoice = await db.Invoices
                    .AsNoTracking()
                    .Include(i => i.Payments)
                    .FirstOrDefaultAsync(i => i.Id == linkMeta.InvoiceId, ct);

                if (IsInvoiceDownloadRevoked(owningInvoice))
                {
                    return "Download access has been revoked because the order was cancelled or refunded";
                }

                var revokedSubIds = await GetRevokedSubscriptionDownloadLinkIdsAsync(
                    db,
                    [(linkMeta.Id, linkMeta.InvoiceId, linkMeta.LineItemId)],
                    ct);
                if (revokedSubIds.Contains(linkMeta.Id))
                {
                    return "Download access has been revoked because the associated subscription is no longer active";
                }

                if (await IsUnderReviewAsync(db, linkMeta.InvoiceId, linkMeta.LineItemId, ct))
                {
                    return OrderUnderReviewMessage;
                }

                var rowsAffected = await db.DownloadLinks
                    .Where(l => l.Id == downloadLinkId &&
                                (!l.ExpiresUtc.HasValue || l.ExpiresUtc > now) &&
                                (!l.MaxDownloads.HasValue || l.DownloadCount < l.MaxDownloads))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(l => l.DownloadCount, l => l.DownloadCount + 1)
                        .SetProperty(l => l.LastDownloadUtc, now), ct);

                if (rowsAffected > 0)
                {
                    return (string?)null;
                }

                var existing = await db.DownloadLinks
                    .AsNoTracking()
                    .Select(l => new { l.Id, l.ExpiresUtc, l.MaxDownloads, l.DownloadCount })
                    .FirstOrDefaultAsync(l => l.Id == downloadLinkId, ct);

                return existing == null
                    ? "Download link not found"
                    : existing.ExpiresUtc.HasValue && existing.ExpiresUtc <= now
                        ? "Download link has expired"
                        : "Download limit reached";
            });
            scope.Complete();
        }

        if (errorMessage != null)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = errorMessage
            });
            return result;
        }

        result.ResultObject = true;
        result.Messages.Add(new ResultMessage
        {
            ResultMessageType = ResultMessageType.Success,
            Message = "Download recorded"
        });

        return result;
    }

    /// <inheritdoc />
    public async Task<List<DownloadLink>> GetCustomerDownloadsAsync(
        GetCustomerDownloadsParameters parameters,
        CancellationToken ct = default)
    {
        return await GetDownloadLinksAsync(
            customerId: parameters.CustomerId,
            invoiceId: null,
            includeExpired: parameters.IncludeExpired,
            filterRevokedSubscriptions: true,
            orderBy: q => q.OrderByDescending(l => l.DateCreated),
            ct);
    }

    /// <inheritdoc />
    public async Task<List<DownloadLink>> GetInvoiceDownloadsAsync(Guid invoiceId, CancellationToken ct = default)
    {
        return await GetDownloadLinksAsync(
            customerId: null,
            invoiceId: invoiceId,
            includeExpired: true,
            filterRevokedSubscriptions: false,
            orderBy: q => q.OrderBy(l => l.FileName),
            ct);
    }

    /// <inheritdoc />
    public async Task<bool> IsDigitalOnlyInvoiceAsync(Guid invoiceId, CancellationToken ct = default)
    {
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null)
            return false;

        var lineItems = (invoice.Orders?.SelectMany(o => o.LineItems ?? []) ?? []).ToList();
        var productIds = lineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (productIds.Count == 0 || lineItems.Any(MayHaveToBeSent))
            return false;

        // Load products (variants) with their ProductRoot sequentially - EFCore scopes are not thread-safe
        var productRoots = new List<ProductRoot?>();
        foreach (var id in productIds)
        {
            var product = await productService.GetProduct(
                new GetProductParameters { ProductId = id, IncludeProductRoot = true }, ct);
            productRoots.Add(product?.ProductRoot);
        }

        // Fail closed: missing/deleted products must NOT be assumed digital-only
        return productRoots.All(p => p != null && p.IsDigitalProduct);

        // A typed-in item has no product to ask. An add-on is a part of the line it belongs to.
        bool MayHaveToBeSent(LineItem line) =>
            !line.ProductId.HasValue &&
            line.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
            !IsMarkedAsNotPhysical(line) &&
            !lineItems.Any(line.IsAddonLinkedToParent);
    }

    private static bool IsMarkedAsNotPhysical(LineItem line) =>
        line.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsPhysicalProduct, out var value) &&
        value.UnwrapJsonElement() is false or "false" or "False";

    /// <inheritdoc />
    public async Task<CrudResult<List<DownloadLink>>> RegenerateDownloadLinksAsync(
        RegenerateDownloadLinksParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<List<DownloadLink>>();

        using var invoiceLock = await AcquireInvoiceLockAsync(parameters.InvoiceId, ct);

        Guid? invoiceStoreId = null;
        if (storeContext != null)
        {
            using var storeLookupScope = efCoreScopeProvider.CreateScope();
            invoiceStoreId = await storeLookupScope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .Where(i => i.Id == parameters.InvoiceId)
                    .Select(i => i.StoreId)
                    .FirstOrDefaultAsync(ct));
            storeLookupScope.Complete();
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoiceStoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

        List<DownloadLink> existingLinks;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            existingLinks = await readScope.ExecuteWithContextAsync(async db =>
                await db.DownloadLinks
                    .AsNoTracking()
                    .Where(l => l.InvoiceId == parameters.InvoiceId)
                    .ToListAsync(ct));
            readScope.Complete();
        }

        // Validate configuration and build replacement links BEFORE deleting any existing links
        var buildResult = await BuildDownloadLinksForInvoiceAsync(
            parameters.InvoiceId,
            parameters.NewExpiryDays,
            existingLinks,
            replaceExisting: true,
            ordersToSkip: [],
            ct);

        if (!buildResult.Success || buildResult.ResultObject == null)
        {
            result.Messages = buildResult.Messages;
            return result;
        }

        var newLinks = buildResult.ResultObject;

        // Files on an order under review that never had a link get one when the hold ends, together with the delivery
        // email. A link created here would stop that email.
        var notDeliveredYet = await GetUndeliveredLinesUnderReviewAsync(parameters.InvoiceId, ct);
        var waitingCount = newLinks.RemoveAll(l => notDeliveredYet.Contains(l.LineItemId));

        // Atomically invalidate old links and persist fresh links in a single transaction
        var invalidatedCount = 0;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invalidatedCount = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var oldLinks = await db.DownloadLinks
                    .Where(l => l.InvoiceId == parameters.InvoiceId)
                    .ToListAsync(ct);

                if (oldLinks.Count > 0)
                {
                    db.DownloadLinks.RemoveRange(oldLinks);
                }

                if (newLinks.Count > 0)
                {
                    await db.DownloadLinks.AddRangeAsync(newLinks, ct);
                }

                await db.SaveChangesAsync(ct);
                return oldLinks.Count;
            });
            scope.Complete();
        }

        if (invalidatedCount > 0)
        {
            logger.LogInformation(
                "Invalidated {Count} old download links for invoice {InvoiceId}",
                invalidatedCount, parameters.InvoiceId);
        }

        await PopulateDownloadUrlsAsync(newLinks, ct);
        result.ResultObject = newLinks;
        var lostCount = CountLostFiles(existingLinks, newLinks);
        if (lostCount > 0)
        {
            logger.LogWarning(
                "Regenerating the download links of invoice {InvoiceId} left the buyer with {Count} file(s) less than before",
                parameters.InvoiceId, lostCount);
            result.AddWarningMessage(
                $"Regenerated {newLinks.Count} download link(s), but the buyer has {lostCount} file(s) less than before. " +
                "Check the files of the digital products on this order.");
        }
        else
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Success,
                Message = $"Regenerated {newLinks.Count} download link(s)"
            });
        }

        if (waitingCount > 0)
        {
            result.AddWarningMessage(
                $"{waitingCount} file(s) are on an order that is on hold. Their links are created and emailed when the hold ends.");
        }

        return result;
    }

    /// <summary>
    /// How many files the buyer loses, counted per order line. A file that the merchant replaced by another is not lost.
    /// </summary>
    private static int CountLostFiles(List<DownloadLink> oldLinks, List<DownloadLink> newLinks)
    {
        var newCounts = newLinks.CountBy(l => l.LineItemId).ToDictionary();
        return oldLinks
            .DistinctBy(GetLinkKey)
            .CountBy(l => l.LineItemId)
            .Sum(old => Math.Max(0, old.Value - newCounts.GetValueOrDefault(old.Key)));
    }

    private static (Guid LineItemId, string MediaId) GetLinkKey(DownloadLink link) =>
        (link.LineItemId, link.MediaId?.Trim() ?? string.Empty);

    /// <summary>
    /// The number of days a link was made for. 0 means that it never expires.
    /// </summary>
    private static int GetExpiryDays(DownloadLink link) =>
        link.ExpiresUtc is { } expires ? Math.Max(1, (int)Math.Round((expires - link.DateCreated).TotalDays)) : 0;

    /// <summary>
    /// Makes the links that an invoice should have, without saving them.
    /// </summary>
    /// <param name="existingLinks">The links that the invoice has now.</param>
    /// <param name="replaceExisting">True to make new links for the files of the existing links too, false to leave those out.</param>
    private async Task<CrudResult<List<DownloadLink>>> BuildDownloadLinksForInvoiceAsync(
        Guid invoiceId,
        int? expiryDaysOverride,
        List<DownloadLink> existingLinks,
        bool replaceExisting,
        HashSet<Guid> ordersToSkip,
        CancellationToken ct)
    {
        var result = new CrudResult<List<DownloadLink>>();

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Invoice not found"
            });
            return result;
        }

        if (IsInvoiceDownloadRevoked(invoice))
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Cannot create download links for a cancelled, deleted, or refunded invoice"
            });
            return result;
        }

        if (invoice.CustomerId == Guid.Empty)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Digital products require a customer account"
            });
            return result;
        }

        var lineItems = (invoice.Orders ?? [])
            .Where(o => !ordersToSkip.Contains(o.Id))
            .SelectMany(o => o.LineItems ?? [])
            .ToList();
        var productIds = lineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        // Load products (variants) with their ProductRoot - EFCore scopes are not thread-safe for concurrent access
        var products = new Dictionary<Guid, ProductRoot>();
        foreach (var id in productIds)
        {
            var product = await productService.GetProduct(
                new GetProductParameters { ProductId = id, IncludeProductRoot = true }, ct);
            if (product?.ProductRoot != null)
                products[id] = product.ProductRoot;
        }

        // A line says which digital products were in its bundle when it was sold. Older orders and imports have no such
        // record: they get the parts that the bundle has now, once.
        var recordedPartIds = lineItems
            .Select(li => (li.Id, PartIds: BundleDigitalParts.GetRecordedIds(li)))
            .Where(x => x.PartIds != null)
            .ToDictionary(x => x.Id, x => x.PartIds!);
        var recordedParts = await BundleDigitalParts.LoadRecordedAsync(efCoreScopeProvider, recordedPartIds.Values.SelectMany(ids => ids), ct);
        var currentParts = await BundleDigitalParts.LoadAsync(
            efCoreScopeProvider,
            lineItems.Where(li => !recordedPartIds.ContainsKey(li.Id)).Select(li => li.ProductId).OfType<Guid>(),
            ct);

        // Two parts of one bundle can hold the same file. The buyer gets it once.
        var linkKeys = replaceExisting ? [] : existingLinks.Select(GetLinkKey).ToHashSet();
        var linksByLine = existingLinks.ToLookup(l => l.LineItemId);

        var linkSpecs = new List<(Guid LineItemId, string MediaId, int? ExpiryDays, int? MaxDownloads)>();
        foreach (var lineItem in lineItems)
        {
            var (own, parts, isAsSold) = GetDigitalProducts(lineItem);
            var deliveredLinks = linksByLine[lineItem.Id].ToList();
            // Without knowing which parts were sold, the files that the buyer already has are the best answer. Files of the
            // product itself do not count: older versions delivered those, but never the parts.
            var ownKeys = (own?.GetDigitalFileIds() ?? []).Select(id => (lineItem.Id, id?.Trim() ?? string.Empty)).ToHashSet();
            var deliveredKeys = isAsSold ? null : deliveredLinks.Select(GetLinkKey).Where(key => !ownKeys.Contains(key)).ToHashSet();
            if (deliveredKeys is { Count: 0 })
            {
                deliveredKeys = null;
            }

            if (own != null)
            {
                AddFiles(lineItem, own, allowedKeys: null);
            }

            foreach (var part in parts)
            {
                AddFiles(lineItem, part, deliveredKeys);
            }

            var hasMissingPart = recordedPartIds.GetValueOrDefault(lineItem.Id)?.Any(id => !recordedParts.ContainsKey(id)) == true;
            if (deliveredKeys == null && !hasMissingPart)
            {
                continue;
            }

            foreach (var link in deliveredLinks.Where(l => linkKeys.Add(GetLinkKey(l))))
            {
                linkSpecs.Add((lineItem.Id, link.MediaId, expiryDaysOverride ?? GetExpiryDays(link), link.MaxDownloads ?? 0));
            }
        }

        if (linkSpecs.Count == 0)
        {
            result.ResultObject = [];
            return result;
        }

        // Validate configuration BEFORE generating HMAC tokens or persisting anything
        var linkConfigError = await ValidateConfigurationAsync(ct);
        if (linkConfigError != null)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = linkConfigError
            });
            return result;
        }

        var links = new List<DownloadLink>(linkSpecs.Count);
        foreach (var (lineItemId, mediaId, expiryDays, maxDownloads) in linkSpecs)
        {
            var fileName = "Download";
            if (Guid.TryParse(mediaId, out var mediaGuid))
            {
                var media = mediaService.GetById(mediaGuid);
                if (media != null)
                {
                    fileName = media.Name ?? "Download";
                }
            }

            links.Add(factory.Create(new CreateDownloadLinkParameters
            {
                InvoiceId = invoice.Id,
                LineItemId = lineItemId,
                CustomerId = invoice.CustomerId,
                MediaId = mediaId,
                FileName = fileName,
                ExpiryDays = expiryDays,
                MaxDownloads = maxDownloads
            }));
        }

        result.ResultObject = links;
        return result;

        // The product itself and the digital parts of a bundle, each with its own files and limits, and whether that is
        // what the buyer paid for
        (ProductRoot? Own, List<ProductRoot> Parts, bool IsAsSold) GetDigitalProducts(LineItem lineItem)
        {
            var productId = lineItem.ProductId ?? Guid.Empty;
            var product = products.GetValueOrDefault(productId);
            var own = product is { IsDigitalProduct: true } ? product : null;
            if (recordedPartIds.TryGetValue(lineItem.Id, out var partIds))
            {
                return (own, partIds.Select(id => recordedParts.GetValueOrDefault(id)).OfType<ProductRoot>().ToList(), true);
            }

            return currentParts.TryGetValue(productId, out var parts)
                ? (own, parts, false)
                : (own, [], own != null);
        }

        void AddFiles(LineItem lineItem, ProductRoot product, HashSet<(Guid LineItemId, string MediaId)>? allowedKeys)
        {
            var expiryDays = expiryDaysOverride ?? product.GetDownloadLinkExpiryDays();
            // Preserve null (use store default) vs explicit 0 (unlimited) vs positive cap
            var maxDownloads = product.GetConfiguredMaxDownloadsPerLink();

            foreach (var mediaId in product.GetDigitalFileIds())
            {
                var key = (lineItem.Id, mediaId?.Trim() ?? string.Empty);
                if (allowedKeys?.Contains(key) != false && linkKeys.Add(key))
                {
                    linkSpecs.Add((lineItem.Id, mediaId!, expiryDays, maxDownloads));
                }
            }
        }
    }

    private async Task<List<DownloadLink>> GetDownloadLinksAsync(
        Guid? customerId,
        Guid? invoiceId,
        bool includeExpired,
        bool filterRevokedSubscriptions,
        Func<IQueryable<DownloadLink>, IOrderedQueryable<DownloadLink>> orderBy,
        CancellationToken ct)
    {
        List<DownloadLink> links;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            links = await scope.ExecuteWithContextAsync(async db =>
            {
                // Join owning Invoices to enforce active store scoping (S10-09) and exclude deleted/cancelled invoices (S07-11)
                var scopedActiveInvoices = db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled);

                var query = from l in db.DownloadLinks.AsNoTracking()
                            join i in scopedActiveInvoices on l.InvoiceId equals i.Id
                            select l;

                if (customerId.HasValue)
                {
                    query = query.Where(l => l.CustomerId == customerId.Value);
                }

                if (invoiceId.HasValue)
                {
                    query = query.Where(l => l.InvoiceId == invoiceId.Value);
                }

                if (!includeExpired)
                {
                    var now = DateTime.UtcNow;
                    query = query.Where(l =>
                        (!l.ExpiresUtc.HasValue || l.ExpiresUtc > now) &&
                        (!l.MaxDownloads.HasValue || l.DownloadCount < l.MaxDownloads));
                }

                var candidateLinks = await orderBy(query).ToListAsync(ct);
                if (candidateLinks.Count == 0)
                {
                    return candidateLinks;
                }

                // Filter out links belonging to fully refunded invoices
                var invoiceIds = candidateLinks.Select(l => l.InvoiceId).Distinct().ToList();
                var owningInvoices = await db.Invoices
                    .AsNoTracking()
                    .Include(i => i.Payments)
                    .Where(i => invoiceIds.Contains(i.Id))
                    .ToDictionaryAsync(i => i.Id, ct);

                var revokedSubLinkIds = filterRevokedSubscriptions
                    ? await GetRevokedSubscriptionDownloadLinkIdsAsync(
                        db,
                        candidateLinks.Select(l => (l.Id, l.InvoiceId, l.LineItemId)).ToList(),
                        ct)
                    : [];

                return candidateLinks
                    .Where(l =>
                        owningInvoices.TryGetValue(l.InvoiceId, out var inv) &&
                        !IsInvoiceDownloadRevoked(inv) &&
                        !revokedSubLinkIds.Contains(l.Id))
                    .ToList();
            });
            scope.Complete();
        }

        await PopulateDownloadUrlsAsync(links, ct);
        return links;
    }

    /// <summary>
    /// Held orders whose files may not be downloaded. The post-purchase window alone does not block a paid download.
    /// </summary>
    private static async Task<HashSet<Guid>> GetOrdersUnderReviewAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        CancellationToken ct)
    {
        var heldOrders = await db.Orders
            .AsNoTracking()
            .Include(o => o.Invoice)
            .Where(o => o.InvoiceId == invoiceId && o.Status == OrderStatus.OnHold)
            .ToListAsync(ct);

        HashSet<Guid> underReview = [];
        foreach (var order in heldOrders)
        {
            if (!await OrderHoldState.CanReleaseAsync(db, order, OrderHoldOwner.PostPurchase, ct))
            {
                underReview.Add(order.Id);
            }
        }

        return underReview;
    }

    private async Task<HashSet<Guid>> GetUndeliveredLinesUnderReviewAsync(Guid invoiceId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var lineIds = await scope.ExecuteWithContextAsync(async db =>
        {
            var underReview = await GetOrdersUnderReviewAsync(db, invoiceId, ct);
            if (underReview.Count == 0)
            {
                return [];
            }

            return await db.LineItems
                .Where(li => li.OrderId != null && underReview.Contains(li.OrderId.Value) &&
                             !db.DownloadLinks.Any(l => l.LineItemId == li.Id))
                .Select(li => li.Id)
                .ToListAsync(ct);
        });
        scope.Complete();
        return [.. lineIds];
    }

    private static async Task<bool> IsUnderReviewAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        Guid lineItemId,
        CancellationToken ct)
    {
        var underReview = await GetOrdersUnderReviewAsync(db, invoiceId, ct);
        if (underReview.Count == 0)
        {
            return false;
        }

        // A link whose line is gone cannot be tied to one order, so any order under review blocks it.
        var orderId = await db.LineItems
            .Where(li => li.Id == lineItemId)
            .Select(li => li.OrderId)
            .FirstOrDefaultAsync(ct);
        return orderId is not { } id || underReview.Contains(id);
    }

    private static async Task<HashSet<Guid>> GetRevokedSubscriptionDownloadLinkIdsAsync(
        MerchelloDbContext db,
        IReadOnlyList<(Guid LinkId, Guid InvoiceId, Guid LineItemId)> links,
        CancellationToken ct)
    {
        var revoked = new HashSet<Guid>();
        if (links.Count == 0)
        {
            return revoked;
        }

        var invoiceIds = links.Select(l => l.InvoiceId).Distinct().ToList();
        var subLinks = await db.SubscriptionInvoices
            .AsNoTracking()
            .Where(si => invoiceIds.Contains(si.InvoiceId) && si.Subscription != null)
            .Select(si => new
            {
                si.InvoiceId,
                ProductId = si.Subscription!.ProductId,
                Status = si.Subscription!.Status,
                ExtendedData = si.Subscription!.ExtendedData
            })
            .ToListAsync(ct);

        if (subLinks.Count == 0)
        {
            return revoked;
        }

        var subInvoiceIdSet = subLinks.Select(s => s.InvoiceId).ToHashSet();
        var candidateLineItemIds = links
            .Where(l => subInvoiceIdSet.Contains(l.InvoiceId) && l.LineItemId != Guid.Empty)
            .Select(l => l.LineItemId)
            .Distinct()
            .ToList();

        var lineItemsById = candidateLineItemIds.Count > 0
            ? await db.LineItems
                .AsNoTracking()
                .Where(li => candidateLineItemIds.Contains(li.Id))
                .Select(li => new { li.Id, li.ProductId, li.ExtendedData })
                .ToDictionaryAsync(li => li.Id, ct)
            : [];

        var subsByInvoice = subLinks
            .GroupBy(s => s.InvoiceId)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var (linkId, invId, lineItemId) in links)
        {
            if (!subsByInvoice.TryGetValue(invId, out var invoiceSubs) || invoiceSubs.Count == 0)
            {
                continue;
            }

            // On mixed carts (one-time digital product + digital subscription), only revoke links belonging to subscription line items
            if (!lineItemsById.TryGetValue(lineItemId, out var lineItem) || !IsSubscriptionLineItem(lineItem.ExtendedData))
            {
                continue;
            }

            var matchingSubs = invoiceSubs.Where(s =>
                (s.ExtendedData != null &&
                 s.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SubscriptionInitialLineItemId, out var rawLineId) &&
                 Guid.TryParse(rawLineId.UnwrapJsonElement()?.ToString(), out var initialLineId) &&
                 initialLineId == lineItemId) ||
                (lineItem.ProductId.HasValue && s.ProductId == lineItem.ProductId.Value))
                .ToList();

            if (matchingSubs.Count == 0)
            {
                matchingSubs = invoiceSubs;
            }

            // Preserve access while Active (including CancelAtPeriodEnd until period ends), Trialing, or PastDue (dunning grace)
            var hasEntitledSubscription = matchingSubs.Any(s =>
                s.Status is SubscriptionStatus.Active or SubscriptionStatus.Trialing or SubscriptionStatus.PastDue);

            if (!hasEntitledSubscription)
            {
                revoked.Add(linkId);
            }
        }

        return revoked;
    }

    private static bool IsSubscriptionLineItem(Dictionary<string, object>? extendedData)
    {
        if (extendedData == null ||
            !extendedData.TryGetValue(Constants.ExtendedDataKeys.IsSubscription, out var raw))
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
        };
    }

    private bool IsInvoiceDownloadRevoked(Invoice? invoice)
    {
        if (invoice == null || invoice.IsDeleted || invoice.IsCancelled)
        {
            return true;
        }

        var payments = invoice.Payments ?? [];
        if (payments.Count == 0)
        {
            return false;
        }

        if (paymentService != null)
        {
            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = payments,
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode
            });
            return paymentStatus.Status is InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack;
        }

        var totalPaid = payments
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType == PaymentType.Payment &&
                        p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount);
        var totalReversed = payments
            .Where(p => p.PaymentSuccess &&
                        p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback)
            .Sum(p => Math.Abs(p.Amount));

        return totalReversed > 0m && (totalPaid - totalReversed) <= 0m;
    }

    /// <summary>
    /// Populates the DownloadUrl property on download links using the host origin root of WebsiteUrl
    /// so DownloadsController ([Route("api/merchello/downloads")]) resolves cleanly on path-prefix multi-stores.
    /// </summary>
    private async Task PopulateDownloadUrlsAsync(IEnumerable<DownloadLink> links, CancellationToken ct)
    {
        var websiteUrl = await GetWebsiteUrlAsync(ct);
        foreach (var link in links)
        {
            link.DownloadUrl = StoreUrlHelper.BuildOriginRootUrl(websiteUrl, $"/api/merchello/downloads/{link.Token}");
        }
    }

    /// <summary>
    /// Validates the HMAC signature in the token using constant-time comparison.
    /// Fails closed when DownloadTokenSecret is empty or shorter than 32 characters.
    /// </summary>
    private bool ValidateTokenSignature(DownloadLink link, string providedToken)
    {
        if (string.IsNullOrEmpty(_settings.DownloadTokenSecret) || _settings.DownloadTokenSecret.Length < 32)
        {
            logger.LogError(
                "Cannot validate download token because Merchello:DownloadTokenSecret is not configured or is shorter than 32 characters");
            return false;
        }

        // Recompute expected signature
        var payload = $"{link.Id}:{link.CustomerId}:{link.MediaId}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_settings.DownloadTokenSecret));
        var expectedHash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));

        // Extract hash from provided token (after the hyphen)
        var parts = providedToken.Split('-', 2);
        if (parts.Length != 2)
            return false;

        // Restore URL-safe Base64 to standard Base64
        var providedHashBase64 = parts[1].Replace("-", "+").Replace("_", "/");

        // Pad base64 if needed
        switch (providedHashBase64.Length % 4)
        {
            case 2: providedHashBase64 += "=="; break;
            case 3: providedHashBase64 += "="; break;
        }

        byte[] providedHash;
        try
        {
            providedHash = Convert.FromBase64String(providedHashBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        // Use constant-time comparison to prevent timing attacks
        return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
    }

    /// <summary>
    /// Validates that digital product configuration is complete.
    /// Returns an error message if configuration is missing, null if valid.
    /// </summary>
    private async Task<string?> ValidateConfigurationAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(await GetWebsiteUrlAsync(ct)))
        {
            logger.LogError(
                "Digital products require Merchello:Store:WebsiteUrl to be configured (e.g., \"https://shop.example.com\")");
            return "Digital product configuration incomplete: Store.WebsiteUrl not configured";
        }

        if (string.IsNullOrEmpty(_settings.DownloadTokenSecret) || _settings.DownloadTokenSecret.Length < 32)
        {
            logger.LogError(
                "Digital products require Merchello:DownloadTokenSecret to be configured with at least 32 characters");
            return "Digital product configuration incomplete: DownloadTokenSecret not configured or too short";
        }

        return null;
    }

    private async Task<string?> GetWebsiteUrlAsync(CancellationToken ct) =>
        _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.Store.WebsiteUrl
            : _settings.Store.WebsiteUrl;

    private static async Task<IDisposable> AcquireInvoiceLockAsync(Guid invoiceId, CancellationToken ct)
    {
        InvoiceLockEntry entry;
        lock (InvoiceLockTableGuard)
        {
            if (!InvoiceLocks.TryGetValue(invoiceId, out entry!))
            {
                entry = new InvoiceLockEntry();
                InvoiceLocks[invoiceId] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct);
            return new InvoiceLockLease(invoiceId, entry);
        }
        catch
        {
            ReleaseInvoiceLockReference(invoiceId, entry, releaseSemaphore: false);
            throw;
        }
    }

    private static void ReleaseInvoiceLockReference(Guid invoiceId, InvoiceLockEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        var shouldDispose = false;
        lock (InvoiceLockTableGuard)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 &&
                InvoiceLocks.TryGetValue(invoiceId, out var current) &&
                ReferenceEquals(current, entry))
            {
                InvoiceLocks.TryRemove(invoiceId, out _);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }
}
