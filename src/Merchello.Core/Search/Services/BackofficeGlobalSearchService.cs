using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Search.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Search.Services;

/// <summary>
/// Cross-entity backoffice global search service backing Umbraco's global search modal.
/// Strictly honors per-domain RBAC capabilities passed from the controller and active <see cref="IStoreContext"/> scoping.
/// </summary>
public class BackofficeGlobalSearchService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    ICurrencyService currencyService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IBackofficeGlobalSearchService
{
    private const int DefaultTake = 20;
    private const int MaxTake = 50;
    private const int MaxPerDomainCandidates = 1000;

    public async Task<BackofficeGlobalSearchResultDto> SearchAsync(
        BackofficeGlobalSearchParameters parameters,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var trimmedQuery = parameters.Query?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedQuery))
        {
            return new BackofficeGlobalSearchResultDto();
        }

        var requestedTypes = parameters.EntityTypes is { Count: > 0 }
            ? parameters.EntityTypes
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        bool IsTypeEnabled(string entityType, bool hasPermission) =>
            hasPermission && (requestedTypes == null || requestedTypes.Contains(entityType));

        var searchProducts = IsTypeEnabled(BackofficeGlobalSearchEntityTypes.Product, parameters.CanSearchProducts);
        var searchOrders = IsTypeEnabled(BackofficeGlobalSearchEntityTypes.Order, parameters.CanSearchOrders);
        var searchCustomers = IsTypeEnabled(BackofficeGlobalSearchEntityTypes.Customer, parameters.CanSearchCustomers);
        var searchDiscounts = IsTypeEnabled(BackofficeGlobalSearchEntityTypes.Discount, parameters.CanSearchDiscounts);
        var searchDraftOrders = IsTypeEnabled(BackofficeGlobalSearchEntityTypes.DraftOrder, parameters.CanSearchDraftOrders);

        if (!searchProducts && !searchOrders && !searchCustomers && !searchDiscounts && !searchDraftOrders)
        {
            return new BackofficeGlobalSearchResultDto();
        }

        var skip = Math.Max(0, parameters.Skip);
        var take = Math.Clamp(parameters.Take <= 0 ? DefaultTake : parameters.Take, 1, MaxTake);
        var perDomainLimit = Math.Min(Math.Max(skip + take, DefaultTake), MaxPerDomainCandidates);

        var lowerQuery = trimmedQuery.ToLowerInvariant();
        var hasGuid = Guid.TryParse(trimmedQuery, out var parsedGuid);

        // Resolve multi-store product allowlist BEFORE opening the EFCoreScope (avoid nested scopes).
        HashSet<Guid>? allowedProductRootIds = null;
        List<Guid>? restrictedCatalogStoreIds = null;
        if (searchProducts)
        {
            allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
            if (allowedProductRootIds != null && storeContext != null)
            {
                var scopeFilter = storeContext.GetScopeFilter();
                if (!scopeFilter.IsAllStores && scopeFilter.StoreId != Guid.Empty)
                {
                    restrictedCatalogStoreIds = [scopeFilter.StoreId];
                }
                else if (scopeFilter.IsAllStores && scopeFilter.AllowedStoreIds is { Count: > 0 })
                {
                    restrictedCatalogStoreIds = scopeFilter.AllowedStoreIds
                        .Where(id => id != Guid.Empty)
                        .Distinct()
                        .ToList();
                }
            }
        }

        var candidates = new List<BackofficeGlobalSearchItemDto>();
        var totalCount = 0;

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
        {
            if (searchProducts)
            {
                var (productCount, productItems) = await SearchProductsAsync(
                    db,
                    lowerQuery,
                    hasGuid ? parsedGuid : null,
                    allowedProductRootIds,
                    restrictedCatalogStoreIds,
                    perDomainLimit,
                    ct);
                totalCount += productCount;
                candidates.AddRange(productItems);
            }

            if (searchOrders)
            {
                var (orderCount, orderItems) = await SearchOrdersAsync(
                    db, lowerQuery, hasGuid ? parsedGuid : null, perDomainLimit, ct);
                totalCount += orderCount;
                candidates.AddRange(orderItems);
            }

            if (searchCustomers)
            {
                var (customerCount, customerItems) = await SearchCustomersAsync(
                    db, lowerQuery, hasGuid ? parsedGuid : null, perDomainLimit, ct);
                totalCount += customerCount;
                candidates.AddRange(customerItems);
            }

            if (searchDiscounts)
            {
                var (discountCount, discountItems) = await SearchDiscountsAsync(
                    db, lowerQuery, hasGuid ? parsedGuid : null, perDomainLimit, ct);
                totalCount += discountCount;
                candidates.AddRange(discountItems);
            }

            if (searchDraftOrders)
            {
                var (draftCount, draftItems) = await SearchDraftOrdersAsync(
                    db, lowerQuery, hasGuid ? parsedGuid : null, perDomainLimit, ct);
                totalCount += draftCount;
                candidates.AddRange(draftItems);
            }

            return true;
        });
        scope.Complete();

        var ordered = candidates
            .OrderByDescending(i => i.Score)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Id)
            .Skip(skip)
            .Take(take)
            .ToList();

        return new BackofficeGlobalSearchResultDto
        {
            Total = totalCount,
            Items = ordered
        };
    }

    private static async Task<(int Total, List<BackofficeGlobalSearchItemDto> Items)> SearchProductsAsync(
        MerchelloDbContext db,
        string lowerQuery,
        Guid? parsedGuid,
        HashSet<Guid>? allowedProductRootIds,
        List<Guid>? restrictedCatalogStoreIds,
        int limit,
        CancellationToken ct)
    {
        if (allowedProductRootIds != null && allowedProductRootIds.Count == 0)
        {
            return (0, []);
        }

        var query = db.RootProducts.AsNoTracking();

        if (allowedProductRootIds != null)
        {
            if (restrictedCatalogStoreIds is { Count: 1 })
            {
                var storeId = restrictedCatalogStoreIds[0];
                query = query.Where(pr =>
                    db.MerchelloStoreProducts.Any(sp => sp.StoreId == storeId && sp.ProductRootId == pr.Id));
            }
            else if (restrictedCatalogStoreIds is { Count: > 1 })
            {
                query = query.Where(pr =>
                    db.MerchelloStoreProducts.Any(sp => restrictedCatalogStoreIds.Contains(sp.StoreId) && sp.ProductRootId == pr.Id));
            }
            else
            {
                query = query.Where(pr => allowedProductRootIds.Contains(pr.Id));
            }
        }

        query = query.Where(pr =>
            (parsedGuid.HasValue && (pr.Id == parsedGuid.Value || pr.Products.Any(p => p.Id == parsedGuid.Value))) ||
            (pr.RootName != null && pr.RootName.ToLower().Contains(lowerQuery)) ||
            (pr.Vendor != null && pr.Vendor.ToLower().Contains(lowerQuery)) ||
            (pr.RootUrl != null && pr.RootUrl.ToLower().Contains(lowerQuery)) ||
            pr.ProductRootTags.Any(rt => rt.ProductTag.NormalizedName.Contains(lowerQuery)) ||
            pr.Products.Any(p =>
                (p.Sku != null && p.Sku.ToLower().Contains(lowerQuery)) ||
                (p.Name != null && p.Name.ToLower().Contains(lowerQuery)) ||
                (p.Gtin != null && p.Gtin.ToLower().Contains(lowerQuery)) ||
                (p.SupplierSku != null && p.SupplierSku.ToLower().Contains(lowerQuery))));

        var total = await query.CountAsync(ct);
        if (total == 0)
        {
            return (0, []);
        }

        var rows = await query
            .OrderBy(pr =>
                parsedGuid.HasValue && (pr.Id == parsedGuid.Value || pr.Products.Any(p => p.Id == parsedGuid.Value)) ? 0 :
                pr.Products.Any(p =>
                    (p.Sku != null && p.Sku.ToLower() == lowerQuery) ||
                    (p.Gtin != null && p.Gtin.ToLower() == lowerQuery) ||
                    (p.SupplierSku != null && p.SupplierSku.ToLower() == lowerQuery)) ? 1 :
                (pr.RootName != null && pr.RootName.ToLower() == lowerQuery) ? 2 :
                pr.Products.Any(p => p.Name != null && p.Name.ToLower() == lowerQuery) ? 3 :
                (pr.Products.Any(p =>
                     (p.Sku != null && p.Sku.ToLower().StartsWith(lowerQuery)) ||
                     (p.Gtin != null && p.Gtin.ToLower().StartsWith(lowerQuery)) ||
                     (p.SupplierSku != null && p.SupplierSku.ToLower().StartsWith(lowerQuery)) ||
                     (p.Name != null && p.Name.ToLower().StartsWith(lowerQuery))) ||
                 (pr.RootName != null && pr.RootName.ToLower().StartsWith(lowerQuery))) ? 4 : 5)
            .ThenBy(pr => pr.RootName)
            .Take(limit)
            .Select(pr => new
            {
                pr.Id,
                pr.RootName,
                pr.RootUrl,
                pr.Vendor,
                pr.Status,
                Tags = pr.ProductRootTags.Select(rt => rt.ProductTag.NormalizedName).ToList(),
                Variants = pr.Products.Select(p => new
                {
                    p.Id,
                    p.Default,
                    p.Sku,
                    p.Name,
                    p.Gtin,
                    p.SupplierSku
                }).ToList()
            })
            .ToListAsync(ct);

        var items = new List<BackofficeGlobalSearchItemDto>(rows.Count);
        foreach (var row in rows)
        {
            var matchedVariant = row.Variants.FirstOrDefault(v =>
                (parsedGuid.HasValue && v.Id == parsedGuid.Value) ||
                (!string.IsNullOrEmpty(v.Sku) && v.Sku.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(v.Gtin) && v.Gtin.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(v.SupplierSku) && v.SupplierSku.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)));

            var primarySku = matchedVariant?.Sku
                ?? row.Variants.FirstOrDefault(v => v.Default && !string.IsNullOrWhiteSpace(v.Sku))?.Sku
                ?? row.Variants.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v.Sku))?.Sku;

            var subtitleParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(primarySku))
            {
                subtitleParts.Add($"SKU: {primarySku}");
            }

            if (!string.IsNullOrWhiteSpace(row.Vendor))
            {
                subtitleParts.Add(row.Vendor);
            }

            if (row.Variants.Count > 1)
            {
                subtitleParts.Add($"{row.Variants.Count} variants");
            }

            var score = ComputeProductScore(
                row.Id,
                row.RootName,
                row.RootUrl,
                row.Vendor,
                row.Tags,
                row.Variants.Select(v => (v.Id, v.Sku, v.Gtin, v.SupplierSku, v.Name)),
                lowerQuery,
                parsedGuid);
            var (statusLabel, statusCss) = row.Status switch
            {
                ProductStatus.Active => ("Active", "positive"),
                ProductStatus.Draft => ("Draft", "warning"),
                ProductStatus.Archived => ("Archived", "default"),
                _ => (row.Status.ToString(), "default")
            };

            items.Add(new BackofficeGlobalSearchItemDto
            {
                Id = row.Id,
                EntityType = BackofficeGlobalSearchEntityTypes.Product,
                Name = !string.IsNullOrWhiteSpace(row.RootName)
                    ? row.RootName
                    : (!string.IsNullOrWhiteSpace(primarySku) ? primarySku : "Untitled Product"),
                Subtitle = subtitleParts.Count > 0 ? string.Join(" · ", subtitleParts) : null,
                Icon = "icon-box",
                StatusLabel = statusLabel,
                StatusCssClass = statusCss,
                Score = score
            });
        }

        return (total, items);
    }

    private async Task<(int Total, List<BackofficeGlobalSearchItemDto> Items)> SearchOrdersAsync(
        MerchelloDbContext db,
        string lowerQuery,
        Guid? parsedGuid,
        int limit,
        CancellationToken ct)
    {
        var query = db.Invoices
            .AsNoTracking()
            .Where(i => !i.IsDeleted)
            .ApplyStoreScope(storeContext, i => i.StoreId)
            .Where(i =>
                (parsedGuid.HasValue && i.Id == parsedGuid.Value) ||
                i.InvoiceNumber.ToLower().Contains(lowerQuery) ||
                (i.PurchaseOrder != null && i.PurchaseOrder.ToLower().Contains(lowerQuery)) ||
                (i.BillingAddress.Name != null && i.BillingAddress.Name.ToLower().Contains(lowerQuery)) ||
                (i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower().Contains(lowerQuery)) ||
                (i.ShippingAddress.Name != null && i.ShippingAddress.Name.ToLower().Contains(lowerQuery)));

        var total = await query.CountAsync(ct);
        if (total == 0)
        {
            return (0, []);
        }

        var invoices = await query
            .Include(i => i.Payments)
            .OrderBy(i =>
                parsedGuid.HasValue && i.Id == parsedGuid.Value ? 0 :
                i.InvoiceNumber.ToLower() == lowerQuery ? 1 :
                i.InvoiceNumber.ToLower().StartsWith(lowerQuery) ? 2 :
                (i.PurchaseOrder != null && i.PurchaseOrder.ToLower() == lowerQuery) ? 3 :
                (i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower() == lowerQuery) ? 4 : 5)
            .ThenByDescending(i => i.DateCreated)
            .Take(limit)
            .ToListAsync(ct);

        var items = new List<BackofficeGlobalSearchItemDto>(invoices.Count);
        foreach (var invoice in invoices)
        {
            var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = invoice.StoreCurrencyCode
            });

            var (statusLabel, statusCss) = invoice.IsCancelled
                ? ("Cancelled", "cancelled")
                : MapPaymentStatusBadge(paymentDetails.Status, paymentDetails.StatusDisplay);

            var formattedTotal = FormatCurrencyAmount(invoice.Total, invoice.CurrencySymbol, invoice.CurrencyCode);
            var customerLabel = !string.IsNullOrWhiteSpace(invoice.BillingAddress.Name)
                ? invoice.BillingAddress.Name
                : invoice.BillingAddress.Email;

            var subtitleParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(customerLabel))
            {
                subtitleParts.Add(customerLabel);
            }

            if (!string.IsNullOrWhiteSpace(invoice.BillingAddress.Email) &&
                !string.Equals(customerLabel, invoice.BillingAddress.Email, StringComparison.OrdinalIgnoreCase))
            {
                subtitleParts.Add(invoice.BillingAddress.Email);
            }

            subtitleParts.Add(formattedTotal);

            var score = ComputeOrderScore(invoice, lowerQuery, parsedGuid);

            items.Add(new BackofficeGlobalSearchItemDto
            {
                Id = invoice.Id,
                EntityType = BackofficeGlobalSearchEntityTypes.Order,
                Name = !string.IsNullOrWhiteSpace(invoice.InvoiceNumber)
                    ? invoice.InvoiceNumber
                    : (!string.IsNullOrWhiteSpace(customerLabel) ? $"Order ({customerLabel})" : "Order"),
                Subtitle = string.Join(" · ", subtitleParts),
                Icon = "icon-receipt-dollar",
                StatusLabel = statusLabel,
                StatusCssClass = statusCss,
                Score = score
            });
        }

        return (total, items);
    }

    private static async Task<(int Total, List<BackofficeGlobalSearchItemDto> Items)> SearchCustomersAsync(
        MerchelloDbContext db,
        string lowerQuery,
        Guid? parsedGuid,
        int limit,
        CancellationToken ct)
    {
        var query = db.Customers
            .AsNoTracking()
            .Where(c => !c.IsAnonymized)
            .Where(c =>
                (parsedGuid.HasValue && c.Id == parsedGuid.Value) ||
                c.Email.ToLower().Contains(lowerQuery) ||
                (c.FirstName != null && c.FirstName.ToLower().Contains(lowerQuery)) ||
                (c.LastName != null && c.LastName.ToLower().Contains(lowerQuery)) ||
                (((c.FirstName ?? "") + " " + (c.LastName ?? "")).ToLower().Contains(lowerQuery)) ||
                (c.Phone != null && c.Phone.ToLower().Contains(lowerQuery)) ||
                (c.TaxExemptionNumber != null && c.TaxExemptionNumber.ToLower().Contains(lowerQuery)));

        var total = await query.CountAsync(ct);
        if (total == 0)
        {
            return (0, []);
        }

        var rows = await query
            .OrderBy(c =>
                parsedGuid.HasValue && c.Id == parsedGuid.Value ? 0 :
                c.Email.ToLower() == lowerQuery ? 1 :
                (((c.FirstName ?? "") + " " + (c.LastName ?? "")).ToLower() == lowerQuery) ? 2 :
                (c.Email.ToLower().StartsWith(lowerQuery) ||
                 (c.FirstName != null && c.FirstName.ToLower().StartsWith(lowerQuery)) ||
                 (c.LastName != null && c.LastName.ToLower().StartsWith(lowerQuery))) ? 3 : 4)
            .ThenByDescending(c => c.DateUpdated)
            .Take(limit)
            .Select(c => new
            {
                c.Id,
                c.Email,
                c.FirstName,
                c.LastName,
                c.Phone,
                c.IsFlagged,
                c.HasAccountTerms,
                c.TaxExempt
            })
            .ToListAsync(ct);

        var items = new List<BackofficeGlobalSearchItemDto>(rows.Count);
        foreach (var row in rows)
        {
            var fullName = $"{row.FirstName} {row.LastName}".Trim();
            var displayName = !string.IsNullOrWhiteSpace(fullName) ? fullName : row.Email;

            var subtitleParts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(fullName) && !string.IsNullOrWhiteSpace(row.Email))
            {
                subtitleParts.Add(row.Email);
            }

            if (!string.IsNullOrWhiteSpace(row.Phone))
            {
                subtitleParts.Add(row.Phone);
            }

            string? statusLabel = null;
            string? statusCss = null;
            if (row.IsFlagged)
            {
                statusLabel = "Flagged";
                statusCss = "danger";
            }
            else if (row.HasAccountTerms)
            {
                statusLabel = "Account";
                statusCss = "info";
            }
            else if (row.TaxExempt)
            {
                statusLabel = "Tax Exempt";
                statusCss = "default";
            }

            var score = ComputeCustomerScore(row.Id, row.Email, fullName, lowerQuery, parsedGuid);

            items.Add(new BackofficeGlobalSearchItemDto
            {
                Id = row.Id,
                EntityType = BackofficeGlobalSearchEntityTypes.Customer,
                Name = displayName,
                Subtitle = subtitleParts.Count > 0 ? string.Join(" · ", subtitleParts) : null,
                Icon = "icon-user",
                StatusLabel = statusLabel,
                StatusCssClass = statusCss,
                Score = score
            });
        }

        return (total, items);
    }

    private async Task<(int Total, List<BackofficeGlobalSearchItemDto> Items)> SearchDiscountsAsync(
        MerchelloDbContext db,
        string lowerQuery,
        Guid? parsedGuid,
        int limit,
        CancellationToken ct)
    {
        var poolMatchedDiscountIds = await db.DiscountCouponCodes
            .AsNoTracking()
            .ApplyStoreScope(storeContext, c => c.StoreId)
            .Where(c => c.Code.ToLower().Contains(lowerQuery))
            .Select(c => c.DiscountId)
            .Distinct()
            .Take(limit)
            .ToListAsync(ct);

        var query = db.Discounts
            .AsNoTracking()
            .ApplyStoreScope(storeContext, d => d.StoreId)
            .Where(d =>
                (parsedGuid.HasValue && d.Id == parsedGuid.Value) ||
                d.Name.ToLower().Contains(lowerQuery) ||
                (d.Code != null && d.Code.ToLower().Contains(lowerQuery)) ||
                (d.Description != null && d.Description.ToLower().Contains(lowerQuery)) ||
                (poolMatchedDiscountIds.Count > 0 && poolMatchedDiscountIds.Contains(d.Id)));

        var total = await query.CountAsync(ct);
        if (total == 0)
        {
            return (0, []);
        }

        var rows = await query
            .OrderBy(d =>
                parsedGuid.HasValue && d.Id == parsedGuid.Value ? 0 :
                (d.Code != null && d.Code.ToLower() == lowerQuery) ? 1 :
                d.Name.ToLower() == lowerQuery ? 2 :
                ((d.Code != null && d.Code.ToLower().StartsWith(lowerQuery)) ||
                 d.Name.ToLower().StartsWith(lowerQuery) ||
                 (poolMatchedDiscountIds.Count > 0 && poolMatchedDiscountIds.Contains(d.Id))) ? 3 : 4)
            .ThenByDescending(d => d.DateUpdated)
            .Take(limit)
            .Select(d => new
            {
                d.Id,
                d.Name,
                d.Code,
                d.Method,
                d.Status,
                d.IsBulkCodePool
            })
            .ToListAsync(ct);

        var items = new List<BackofficeGlobalSearchItemDto>(rows.Count);
        foreach (var row in rows)
        {
            var subtitle = !string.IsNullOrWhiteSpace(row.Code)
                ? $"Code: {row.Code}"
                : row.IsBulkCodePool
                    ? "Bulk code pool"
                    : row.Method == DiscountMethod.Automatic
                        ? "Automatic discount"
                        : null;

            var (statusLabel, statusCss) = row.Status switch
            {
                DiscountStatus.Active => ("Active", "positive"),
                DiscountStatus.Scheduled => ("Scheduled", "info"),
                DiscountStatus.Draft => ("Draft", "warning"),
                DiscountStatus.Expired => ("Expired", "default"),
                DiscountStatus.Disabled => ("Disabled", "danger"),
                _ => (row.Status.ToString(), "default")
            };

            var score = ComputeDiscountScore(row.Id, row.Name, row.Code, poolMatchedDiscountIds.Contains(row.Id), lowerQuery, parsedGuid);

            items.Add(new BackofficeGlobalSearchItemDto
            {
                Id = row.Id,
                EntityType = BackofficeGlobalSearchEntityTypes.Discount,
                Name = row.Name,
                Subtitle = subtitle,
                Icon = "icon-tag",
                StatusLabel = statusLabel,
                StatusCssClass = statusCss,
                Score = score
            });
        }

        return (total, items);
    }

    private async Task<(int Total, List<BackofficeGlobalSearchItemDto> Items)> SearchDraftOrdersAsync(
        MerchelloDbContext db,
        string lowerQuery,
        Guid? parsedGuid,
        int limit,
        CancellationToken ct)
    {
        var query = db.DraftOrders
            .AsNoTracking()
            .ApplyStoreScope(storeContext, d => d.StoreId)
            .Where(d =>
                (parsedGuid.HasValue && d.Id == parsedGuid.Value) ||
                d.DraftNumber.ToLower().Contains(lowerQuery) ||
                (d.CustomerEmail != null && d.CustomerEmail.ToLower().Contains(lowerQuery)) ||
                (d.BillingAddress.Name != null && d.BillingAddress.Name.ToLower().Contains(lowerQuery)) ||
                (d.PurchaseOrder != null && d.PurchaseOrder.ToLower().Contains(lowerQuery)) ||
                (d.Notes != null && d.Notes.ToLower().Contains(lowerQuery)));

        var total = await query.CountAsync(ct);
        if (total == 0)
        {
            return (0, []);
        }

        var rows = await query
            .OrderBy(d =>
                parsedGuid.HasValue && d.Id == parsedGuid.Value ? 0 :
                d.DraftNumber.ToLower() == lowerQuery ? 1 :
                d.DraftNumber.ToLower().StartsWith(lowerQuery) ? 2 :
                (d.PurchaseOrder != null && d.PurchaseOrder.ToLower() == lowerQuery) ? 3 :
                (d.CustomerEmail != null && d.CustomerEmail.ToLower() == lowerQuery) ? 4 : 5)
            .ThenByDescending(d => d.DateCreated)
            .Take(limit)
            .Select(d => new
            {
                d.Id,
                d.DraftNumber,
                d.Status,
                d.CustomerEmail,
                BillingName = d.BillingAddress.Name,
                d.Total,
                d.CurrencySymbol,
                d.CurrencyCode,
                d.PurchaseOrder
            })
            .ToListAsync(ct);

        var items = new List<BackofficeGlobalSearchItemDto>(rows.Count);
        foreach (var row in rows)
        {
            var subtitleParts = new List<string>(3);
            var customerLabel = !string.IsNullOrWhiteSpace(row.BillingName)
                ? row.BillingName
                : row.CustomerEmail;
            if (!string.IsNullOrWhiteSpace(customerLabel))
            {
                subtitleParts.Add(customerLabel);
            }

            if (!string.IsNullOrWhiteSpace(row.CustomerEmail) &&
                !string.Equals(customerLabel, row.CustomerEmail, StringComparison.OrdinalIgnoreCase))
            {
                subtitleParts.Add(row.CustomerEmail);
            }

            subtitleParts.Add(FormatCurrencyAmount(row.Total, row.CurrencySymbol, row.CurrencyCode));

            var (statusLabel, statusCss) = row.Status switch
            {
                DraftOrderStatus.Open => ("Open", "info"),
                DraftOrderStatus.LinkSent => ("Link Sent", "warning"),
                DraftOrderStatus.Completed => ("Completed", "positive"),
                DraftOrderStatus.Expired => ("Expired", "default"),
                DraftOrderStatus.Cancelled => ("Cancelled", "cancelled"),
                _ => (row.Status.ToString(), "default")
            };

            var score = ComputeDraftOrderScore(row.Id, row.DraftNumber, row.CustomerEmail, row.BillingName, row.PurchaseOrder, lowerQuery, parsedGuid);

            items.Add(new BackofficeGlobalSearchItemDto
            {
                Id = row.Id,
                EntityType = BackofficeGlobalSearchEntityTypes.DraftOrder,
                Name = row.DraftNumber,
                Subtitle = string.Join(" · ", subtitleParts),
                Icon = "icon-notepad",
                StatusLabel = statusLabel,
                StatusCssClass = statusCss,
                Score = score
            });
        }

        return (total, items);
    }

    private string FormatCurrencyAmount(decimal amount, string? currencySymbol, string currencyCode)
    {
        if (!string.IsNullOrWhiteSpace(currencySymbol))
        {
            var decimals = currencyService.GetDecimalPlaces(currencyCode);
            return currencyService.FormatWithSymbol(amount, currencySymbol, decimals);
        }

        return currencyService.FormatAmount(amount, currencyCode);
    }

    private static (string Label, string CssClass) MapPaymentStatusBadge(InvoicePaymentStatus status, string display) =>
        status switch
        {
            InvoicePaymentStatus.Paid => (display, "paid"),
            InvoicePaymentStatus.PartiallyPaid => (display, "partial"),
            InvoicePaymentStatus.Authorized => (display, "authorized"),
            InvoicePaymentStatus.AwaitingPayment => (display, "awaiting"),
            InvoicePaymentStatus.Refunded => (display, "refunded"),
            InvoicePaymentStatus.PartiallyRefunded => (display, "partially-refunded"),
            InvoicePaymentStatus.ChargedBack => (display, "charged-back"),
            _ => (display, "unpaid")
        };

    private static double ComputeProductScore(
        Guid id,
        string? rootName,
        string? rootUrl,
        string? vendor,
        IEnumerable<string> normalizedTags,
        IEnumerable<(Guid Id, string? Sku, string? Gtin, string? SupplierSku, string? Name)> variants,
        string lowerQuery,
        Guid? parsedGuid)
    {
        if (parsedGuid.HasValue && id == parsedGuid.Value)
        {
            return 1000;
        }

        double score = 10;
        foreach (var variant in variants)
        {
            if (parsedGuid.HasValue && variant.Id == parsedGuid.Value)
            {
                return 1000;
            }

            foreach (var code in new[] { variant.Sku, variant.Gtin, variant.SupplierSku })
            {
                if (string.IsNullOrWhiteSpace(code)) continue;
                if (code.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 950);
                else if (code.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 800);
                else if (code.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 650);
            }

            if (!string.IsNullOrWhiteSpace(variant.Name))
            {
                if (variant.Name.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 850);
                else if (variant.Name.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 700);
                else if (variant.Name.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 520);
            }
        }

        if (!string.IsNullOrWhiteSpace(rootName))
        {
            if (rootName.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 900);
            else if (rootName.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 750);
            else if (rootName.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 550);
        }

        if ((!string.IsNullOrWhiteSpace(rootUrl) && rootUrl.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) ||
            normalizedTags.Any(t => !string.IsNullOrWhiteSpace(t) && t.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)))
        {
            score = Math.Max(score, 460);
        }

        if (!string.IsNullOrWhiteSpace(vendor) && vendor.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 400);
        }

        return score;
    }

    private static double ComputeOrderScore(Invoice invoice, string lowerQuery, Guid? parsedGuid)
    {
        if (parsedGuid.HasValue && invoice.Id == parsedGuid.Value)
        {
            return 1000;
        }

        if (invoice.InvoiceNumber.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 960;
        if (invoice.InvoiceNumber.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 820;
        if (invoice.InvoiceNumber.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 700;
        if (!string.IsNullOrWhiteSpace(invoice.PurchaseOrder) &&
            invoice.PurchaseOrder.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 620;
        if (!string.IsNullOrWhiteSpace(invoice.BillingAddress.Email) &&
            invoice.BillingAddress.Email.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 600;
        return 450;
    }

    private static double ComputeCustomerScore(Guid id, string email, string fullName, string lowerQuery, Guid? parsedGuid)
    {
        if (parsedGuid.HasValue && id == parsedGuid.Value)
        {
            return 1000;
        }

        if (email.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 940;
        if (fullName.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 900;
        if (email.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase) ||
            fullName.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 740;
        return 500;
    }

    private static double ComputeDiscountScore(
        Guid id,
        string name,
        string? code,
        bool matchedPoolCode,
        string lowerQuery,
        Guid? parsedGuid)
    {
        if (parsedGuid.HasValue && id == parsedGuid.Value)
        {
            return 1000;
        }

        if (!string.IsNullOrWhiteSpace(code) && code.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 950;
        if (matchedPoolCode) return 840;
        if (!string.IsNullOrWhiteSpace(code) && code.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 800;
        if (name.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 880;
        if (name.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 720;
        return 480;
    }

    private static double ComputeDraftOrderScore(
        Guid id,
        string draftNumber,
        string? customerEmail,
        string? billingName,
        string? purchaseOrder,
        string lowerQuery,
        Guid? parsedGuid)
    {
        if (parsedGuid.HasValue && id == parsedGuid.Value)
        {
            return 1000;
        }

        if (draftNumber.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 950;
        if (draftNumber.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 810;
        if (draftNumber.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 690;
        if (!string.IsNullOrWhiteSpace(purchaseOrder) &&
            purchaseOrder.Contains(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 600;
        if (!string.IsNullOrWhiteSpace(customerEmail) &&
            customerEmail.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 580;
        if (!string.IsNullOrWhiteSpace(billingName) &&
            billingName.StartsWith(lowerQuery, StringComparison.OrdinalIgnoreCase)) return 540;
        return 440;
    }
}
