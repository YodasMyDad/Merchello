using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Persistent HMAC-signed order status URL and Guest Order Lookup service.
/// </summary>
public class OrderStatusLookupService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    ILogger<OrderStatusLookupService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null) : IOrderStatusLookupService
{
    private const string TokenVersion = "v1";
    private const int MinSecretLength = 32;
    private const string DownloadSecretDomainSalt = "merchello:order-status-token:v1";

    public async Task<string> GenerateOrderStatusTokenAsync(
        Invoice invoice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var keyBytes = await ResolveSigningKeyBytesAsync(invoice.StoreId, cancellationToken);
        return ComputeToken(invoice, keyBytes);
    }

    public async Task<string> BuildOrderStatusUrlAsync(
        Invoice invoice,
        string? storeWebsiteUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var token = await GenerateOrderStatusTokenAsync(invoice, cancellationToken);
        var effectiveWebsiteUrl = await ResolveStoreWebsiteUrlAsync(storeWebsiteUrl, cancellationToken);
        var relativePath = $"/checkout/order-status/{token}";
        return string.IsNullOrWhiteSpace(effectiveWebsiteUrl)
            ? relativePath
            : StoreUrlHelper.BuildStorefrontUrl(effectiveWebsiteUrl, relativePath);
    }

    public async Task<OrderStatusViewDto?> GetOrderStatusByTokenAsync(
        string token,
        string? storeWebsiteUrl = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseToken(token, out var invoiceId, out var providedSigBytes))
        {
            return null;
        }

        // Phase 1: Short read scope to load invoice + customer anonymization flag + warehouses
        var loaded = await LoadInvoiceSnapshotByIdAsync(invoiceId, cancellationToken);
        if (loaded == null)
        {
            return null;
        }

        var (invoice, isCustomerAnonymized, warehousesById) = loaded.Value;
        if (isCustomerAnonymized)
        {
            return null;
        }

        // Phase 2: Resolve signing key (may lazily persist on first use in its own short write scope)
        var keyBytes = await ResolveSigningKeyBytesAsync(invoice.StoreId, cancellationToken);
        var expectedSigBytes = ComputeSignatureBytes(invoice, keyBytes);

        if (providedSigBytes.Length != expectedSigBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(providedSigBytes, expectedSigBytes))
        {
            return null;
        }

        var effectiveWebsiteUrl = await ResolveStoreWebsiteUrlAsync(storeWebsiteUrl, cancellationToken);
        var relativePath = $"/checkout/order-status/{token.Trim()}";
        var statusUrl = string.IsNullOrWhiteSpace(effectiveWebsiteUrl)
            ? relativePath
            : StoreUrlHelper.BuildStorefrontUrl(effectiveWebsiteUrl, relativePath);

        return MapToOrderStatusView(invoice, warehousesById, statusUrl);
    }

    public async Task<(OrderStatusViewDto? Order, string? Token, string? OrderStatusUrl)> LookupOrderAsync(
        string orderNumber,
        string email,
        string? storeWebsiteUrl = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(orderNumber) || string.IsNullOrWhiteSpace(email))
        {
            return (null, null, null);
        }

        var normalizedOrderNumber = orderNumber.Trim().TrimStart('#').Trim();
        var normalizedEmail = email.Trim().ToLowerInvariant();
        if (normalizedOrderNumber.Length == 0 || normalizedOrderNumber.Length > 100 ||
            normalizedEmail.Length == 0 || normalizedEmail.Length > 254)
        {
            return (null, null, null);
        }

        // Phase 1: Load matching store-scoped non-deleted invoice candidates by InvoiceNumber
        var loaded = await LoadInvoiceSnapshotByNumberAndEmailAsync(
            normalizedOrderNumber,
            normalizedEmail,
            cancellationToken);

        if (loaded == null)
        {
            return (null, null, null);
        }

        var (invoice, warehousesById) = loaded.Value;

        // Phase 2: Mint persistent signed URL for bookmarking & PRG redirect
        var token = await GenerateOrderStatusTokenAsync(invoice, cancellationToken);
        var effectiveWebsiteUrl = await ResolveStoreWebsiteUrlAsync(storeWebsiteUrl, cancellationToken);
        var relativePath = $"/checkout/order-status/{token}";
        var statusUrl = string.IsNullOrWhiteSpace(effectiveWebsiteUrl)
            ? relativePath
            : StoreUrlHelper.BuildStorefrontUrl(effectiveWebsiteUrl, relativePath);

        var dto = MapToOrderStatusView(invoice, warehousesById, statusUrl);
        return (dto, token, statusUrl);
    }

    private async Task<(Invoice Invoice, bool IsCustomerAnonymized, Dictionary<Guid, Warehouse> WarehousesById)?> LoadInvoiceSnapshotByIdAsync(
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var snapshot = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Include(i => i.Payments)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.LineItems)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.Shipments)
                .AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

            if (invoice == null)
            {
                return ((Invoice, bool, Dictionary<Guid, Warehouse>)?)null;
            }

            var isAnonymized = await db.Customers
                .AsNoTracking()
                .Where(c => c.Id == invoice.CustomerId)
                .Select(c => c.IsAnonymized)
                .FirstOrDefaultAsync(cancellationToken);

            var warehousesById = await LoadOrderWarehousesAsync(db, invoice, cancellationToken);
            return (invoice, isAnonymized, warehousesById);
        });
        scope.Complete();
        return snapshot;
    }

    private async Task<(Invoice Invoice, Dictionary<Guid, Warehouse> WarehousesById)?> LoadInvoiceSnapshotByNumberAndEmailAsync(
        string normalizedOrderNumber,
        string normalizedEmail,
        CancellationToken cancellationToken)
    {
        var upperOrderNumber = normalizedOrderNumber.ToUpperInvariant();

        using var scope = efCoreScopeProvider.CreateScope();
        var snapshot = await scope.ExecuteWithContextAsync(async db =>
        {
            var candidates = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Include(i => i.Payments)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.LineItems)
                .Include(i => i.Orders!)
                    .ThenInclude(o => o.Shipments)
                .AsSplitQuery()
                .Where(i => !i.IsDeleted &&
                            i.InvoiceNumber != null &&
                            i.InvoiceNumber.ToUpper() == upperOrderNumber)
                .OrderByDescending(i => i.DateCreated)
                .Take(5)
                .ToListAsync(cancellationToken);

            if (candidates.Count == 0)
            {
                return ((Invoice, Dictionary<Guid, Warehouse>)?)null;
            }

            var customerIds = candidates.Select(c => c.CustomerId).Distinct().ToList();
            var customersById = await db.Customers
                .AsNoTracking()
                .Where(c => customerIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Email, c.IsAnonymized })
                .ToDictionaryAsync(c => c.Id, cancellationToken);

            foreach (var candidate in candidates)
            {
                if (customersById.TryGetValue(candidate.CustomerId, out var customer) && customer.IsAnonymized)
                {
                    continue;
                }

                var billingEmail = candidate.BillingAddress?.Email?.Trim().ToLowerInvariant();
                var shippingEmail = candidate.ShippingAddress?.Email?.Trim().ToLowerInvariant();
                var customerEmail = customersById.TryGetValue(candidate.CustomerId, out var cInfo)
                    ? cInfo.Email?.Trim().ToLowerInvariant()
                    : null;

                var emailMatches =
                    string.Equals(billingEmail, normalizedEmail, StringComparison.Ordinal) ||
                    string.Equals(shippingEmail, normalizedEmail, StringComparison.Ordinal) ||
                    string.Equals(customerEmail, normalizedEmail, StringComparison.Ordinal);

                if (emailMatches)
                {
                    var warehousesById = await LoadOrderWarehousesAsync(db, candidate, cancellationToken);
                    return (candidate, warehousesById);
                }
            }

            return null;
        });
        scope.Complete();
        return snapshot;
    }

    private static async Task<Dictionary<Guid, Warehouse>> LoadOrderWarehousesAsync(
        MerchelloDbContext db,
        Invoice invoice,
        CancellationToken cancellationToken)
    {
        var warehouseIds = (invoice.Orders ?? [])
            .Select(o => o.WarehouseId)
            .Concat((invoice.Orders ?? []).SelectMany(o => o.Shipments ?? []).Select(s => s.WarehouseId))
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (warehouseIds.Count == 0)
        {
            return [];
        }

        return await db.Warehouses
            .AsNoTracking()
            .Where(w => warehouseIds.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, cancellationToken);
    }

    private async Task<byte[]> ResolveSigningKeyBytesAsync(Guid? invoiceStoreId, CancellationToken cancellationToken)
    {
        // 1. Explicit configuration takes top priority (multi-node/KeyVault friendly)
        var configuredSecret = settings.Value.OrderStatusTokenSecret;
        if (!string.IsNullOrWhiteSpace(configuredSecret) && configuredSecret.Trim().Length >= MinSecretLength)
        {
            return Encoding.UTF8.GetBytes(configuredSecret.Trim());
        }

        // 2. Domain-separated derivation from DownloadTokenSecret when configured
        var downloadSecret = settings.Value.DownloadTokenSecret;
        if (!string.IsNullOrWhiteSpace(downloadSecret) && downloadSecret.Trim().Length >= MinSecretLength)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(downloadSecret.Trim()));
            return hmac.ComputeHash(Encoding.UTF8.GetBytes(DownloadSecretDomainSalt));
        }

        // 3. Auto-generated persistent DB signing secret on MerchelloStore (survives restarts & clusters)
        var targetStoreId = invoiceStoreId is { } sid && sid != Guid.Empty
            ? sid
            : (storeContext?.CurrentStoreId is { } currentSid && currentSid != Guid.Empty ? currentSid : (Guid?)null);

        string? persistedSecret = null;
        Guid? resolvedStoreRowId = null;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (resolvedStoreRowId, persistedSecret) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var storeQuery = db.MerchelloStores.AsNoTracking();
                var row = targetStoreId.HasValue
                    ? await storeQuery
                        .Where(s => s.Id == targetStoreId.Value)
                        .Select(s => new { s.Id, s.OrderStatusSigningSecret })
                        .FirstOrDefaultAsync(cancellationToken)
                    : null;

                row ??= await storeQuery
                    .OrderByDescending(s => s.IsDefault)
                    .ThenBy(s => s.SortOrder)
                    .Select(s => new { s.Id, s.OrderStatusSigningSecret })
                    .FirstOrDefaultAsync(cancellationToken);

                return row != null ? ((Guid?)row.Id, row.OrderStatusSigningSecret) : ((Guid?)null, (string?)null);
            });
            readScope.Complete();
        }

        if (!string.IsNullOrWhiteSpace(persistedSecret) && persistedSecret.Length >= MinSecretLength)
        {
            return Encoding.UTF8.GetBytes(persistedSecret);
        }

        if (resolvedStoreRowId.HasValue)
        {
            var generatedSecret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            try
            {
                string? finalSecret;
                using (var writeScope = efCoreScopeProvider.CreateScope())
                {
                    finalSecret = await writeScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        // Atomic compare-and-swap so concurrent nodes never overwrite each other's secret
                        await db.MerchelloStores
                            .Where(s => s.Id == resolvedStoreRowId.Value &&
                                        (s.OrderStatusSigningSecret == null || s.OrderStatusSigningSecret == ""))
                            .ExecuteUpdateAsync(
                                setters => setters.SetProperty(s => s.OrderStatusSigningSecret, generatedSecret),
                                cancellationToken);

                        return await db.MerchelloStores
                            .AsNoTracking()
                            .Where(s => s.Id == resolvedStoreRowId.Value)
                            .Select(s => s.OrderStatusSigningSecret)
                            .FirstOrDefaultAsync(cancellationToken);
                    });
                    writeScope.Complete();
                }

                if (!string.IsNullOrWhiteSpace(finalSecret) && finalSecret.Length >= MinSecretLength)
                {
                    return Encoding.UTF8.GetBytes(finalSecret);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to persist auto-generated order status signing secret on store {StoreId}.", resolvedStoreRowId);
            }
        }

        // Last-resort deterministic fallback only when no MerchelloStore row exists yet (e.g. bare unit tests).
        return SHA256.HashData(Encoding.UTF8.GetBytes($"merchello-ephemeral-order-status:{resolvedStoreRowId ?? Guid.Empty:N}"));
    }

    private static string ComputeToken(Invoice invoice, byte[] keyBytes)
    {
        var signatureBytes = ComputeSignatureBytes(invoice, keyBytes);
        var signature = WebEncoders.Base64UrlEncode(signatureBytes);
        return $"{TokenVersion}.{invoice.Id:N}.{signature}";
    }

    private static byte[] ComputeSignatureBytes(Invoice invoice, byte[] keyBytes)
    {
        var normalizedNumber = invoice.InvoiceNumber?.Trim().ToUpperInvariant() ?? string.Empty;
        var normalizedEmail = invoice.BillingAddress?.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        // Use UTC Unix seconds so sub-second rounding differences between SQLite, SQL Server, and in-memory DateTime never drift.
        var createdUnixSeconds = new DateTimeOffset(DateTime.SpecifyKind(invoice.DateCreated, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var payload = $"{TokenVersion}:{invoice.Id:N}:{normalizedNumber}:{normalizedEmail}:{createdUnixSeconds}";
        using var hmac = new HMACSHA256(keyBytes);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
    }

    private static bool TryParseToken(string? token, out Guid invoiceId, out byte[] signatureBytes)
    {
        invoiceId = Guid.Empty;
        signatureBytes = [];

        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var parts = token.Trim().Split('.');
        if (parts.Length != 3 ||
            !string.Equals(parts[0], TokenVersion, StringComparison.Ordinal) ||
            !Guid.TryParseExact(parts[1], "N", out invoiceId) ||
            invoiceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(parts[2]) ||
            parts[2].Length > 128)
        {
            return false;
        }

        try
        {
            signatureBytes = WebEncoders.Base64UrlDecode(parts[2]);
            return signatureBytes.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task<string?> ResolveStoreWebsiteUrlAsync(string? overrideWebsiteUrl, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(overrideWebsiteUrl))
        {
            return overrideWebsiteUrl.Trim();
        }

        if (storeSettingsService != null)
        {
            try
            {
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.WebsiteUrl))
                {
                    return runtime.Merchello.Store.WebsiteUrl.Trim();
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not resolve store WebsiteUrl from runtime store settings.");
            }
        }

        return settings.Value.Store.WebsiteUrl;
    }

    private OrderStatusViewDto MapToOrderStatusView(
        Invoice invoice,
        Dictionary<Guid, Warehouse> warehousesById,
        string orderStatusUrl)
    {
        var currencyCode = !string.IsNullOrWhiteSpace(invoice.CurrencyCode)
            ? invoice.CurrencyCode
            : settings.Value.StoreCurrencyCode;
        var currencyInfo = currencyService.GetCurrency(currencyCode);
        var symbol = !string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
            ? invoice.CurrencySymbol
            : currencyInfo.Symbol;
        var decimalPlaces = currencyInfo.DecimalPlaces;

        string FormatAmount(decimal amount) =>
            currencyService.FormatWithSymbol(currencyService.Round(amount, currencyCode), symbol, decimalPlaces);

        var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = currencyCode
        });

        var orders = invoice.Orders?.ToList() ?? [];
        var isLocalPickup = orders.Any(o => o.FulfillmentType == ShipmentType.LocalPickup);
        var (fulfillmentLabel, fulfillmentCss) = ResolveFulfillmentStatus(orders, invoice.IsCancelled);
        var (paymentLabel, paymentCss) = ResolvePaymentStatusBadge(paymentDetails.Status, invoice.IsCancelled);

        var lineItems = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .Select(li =>
            {
                var lineTotal = li.Amount * li.Quantity;
                return new CheckoutLineItemDto
                {
                    Id = li.Id,
                    ProductId = li.ProductId,
                    Sku = li.Sku ?? string.Empty,
                    Name = li.Name ?? string.Empty,
                    ProductRootName = li.GetProductRootName(),
                    Quantity = li.Quantity,
                    UnitPrice = li.Amount,
                    LineTotal = lineTotal,
                    FormattedUnitPrice = FormatAmount(li.Amount),
                    FormattedLineTotal = FormatAmount(lineTotal),
                    DisplayUnitPrice = li.Amount,
                    DisplayLineTotal = lineTotal,
                    FormattedDisplayUnitPrice = FormatAmount(li.Amount),
                    FormattedDisplayLineTotal = FormatAmount(lineTotal),
                    LineItemType = li.LineItemType
                };
            })
            .ToList();

        var hasDigitalProducts = orders.Any(o =>
            string.Equals(o.ShippingProviderKey, "digital", StringComparison.OrdinalIgnoreCase)) ||
            orders.SelectMany(o => o.LineItems ?? []).Any(li =>
                li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsPhysicalProduct, out var phys) &&
                string.Equals(phys.UnwrapJsonElement()?.ToString(), "false", StringComparison.OrdinalIgnoreCase));

        var deliveryMethods = orders
            .Where(o => !(string.Equals(o.ShippingProviderKey, "digital", StringComparison.OrdinalIgnoreCase) && o.ShippingCost == 0m))
            .Select(o =>
            {
                warehousesById.TryGetValue(o.WarehouseId, out var wh);
                var orderIsPickup = o.FulfillmentType == ShipmentType.LocalPickup;
                return new ShipmentSummaryDto
                {
                    ShippingMethodName = !string.IsNullOrWhiteSpace(o.ShippingServiceName)
                        ? o.ShippingServiceName
                        : orderIsPickup
                            ? (wh?.Name != null ? $"Local Pickup — {wh.Name}" : "Local Pickup")
                            : "Standard Shipping",
                    DeliveryEstimate = orderIsPickup ? wh?.ExpectedReadyTimeLabel : null,
                    Cost = o.ShippingCost,
                    FormattedCost = o.ShippingCost <= 0m ? "Free" : FormatAmount(o.ShippingCost),
                    IsLocalPickup = orderIsPickup,
                    PickupWarehouseName = orderIsPickup ? wh?.Name : null,
                    PickupAddressSummary = orderIsPickup && wh != null ? FormatAddressOneLine(wh.Address) : null,
                    PickupInstructions = orderIsPickup ? wh?.PickupInstructions : null,
                    ExpectedReadyTimeLabel = orderIsPickup ? wh?.ExpectedReadyTimeLabel : null
                };
            })
            .ToList();

        var shipments = orders
            .SelectMany(o => (o.Shipments ?? []).Select(s => (Order: o, Shipment: s)))
            .Where(x => x.Shipment.Status != ShipmentStatus.Cancelled)
            .OrderBy(x => x.Shipment.DateCreated)
            .Select(x =>
            {
                warehousesById.TryGetValue(x.Shipment.WarehouseId, out var wh);
                var shipmentIsPickup = x.Shipment.ShipmentType == ShipmentType.LocalPickup ||
                                       x.Order.FulfillmentType == ShipmentType.LocalPickup;
                return new OrderStatusShipmentDto
                {
                    ShipmentId = x.Shipment.Id,
                    ShipmentType = shipmentIsPickup ? ShipmentType.LocalPickup : ShipmentType.Parcel,
                    IsLocalPickup = shipmentIsPickup,
                    Status = x.Shipment.Status,
                    StatusLabel = x.Shipment.Status.ToLabel(),
                    StatusCssClass = x.Shipment.Status.ToCssClass(),
                    Carrier = shipmentIsPickup ? null : x.Shipment.Carrier,
                    TrackingNumber = shipmentIsPickup ? null : x.Shipment.TrackingNumber,
                    TrackingUrl = shipmentIsPickup ? null : SanitizeTrackingUrl(x.Shipment.TrackingUrl),
                    ShippedDate = x.Shipment.ShippedDate,
                    ActualDeliveryDate = x.Shipment.ActualDeliveryDate,
                    ReadyForPickupDate = x.Shipment.ReadyForPickupDate,
                    PickedUpDate = x.Shipment.PickedUpDate,
                    PickupWarehouseName = shipmentIsPickup ? wh?.Name : null,
                    PickupAddressSummary = shipmentIsPickup && wh != null ? FormatAddressOneLine(wh.Address) : null,
                    PickupInstructions = shipmentIsPickup ? wh?.PickupInstructions : null,
                    ExpectedReadyTimeLabel = shipmentIsPickup ? wh?.ExpectedReadyTimeLabel : null,
                    PickupOperatingHours = shipmentIsPickup && wh != null ? wh.PickupOperatingHours : [],
                    Items = (x.Shipment.LineItems ?? [])
                        .Select(li => new OrderStatusShipmentItemDto
                        {
                            Name = li.Name ?? string.Empty,
                            Sku = li.Sku,
                            Quantity = li.Quantity
                        })
                        .ToList()
                };
            })
            .ToList();

        var shippingTotal = orders.Sum(o => o.ShippingCost);
        var primaryPayment = (invoice.Payments ?? [])
            .Where(p => p.PaymentType == PaymentType.Payment && p.PaymentSuccess)
            .OrderByDescending(p => p.DateCreated)
            .FirstOrDefault();

        return new OrderStatusViewDto
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            OrderDate = invoice.DateCreated,
            CustomerEmail = invoice.BillingAddress?.Email ?? string.Empty,
            PaymentStatus = paymentLabel,
            PaymentStatusCssClass = paymentCss,
            FulfillmentStatus = fulfillmentLabel,
            FulfillmentStatusCssClass = fulfillmentCss,
            IsCancelled = invoice.IsCancelled,
            CancellationReason = invoice.CancellationReason,
            IsRefunded = paymentDetails.Status == InvoicePaymentStatus.Refunded,
            IsLocalPickup = isLocalPickup,
            HasDigitalProducts = hasDigitalProducts,
            PaymentMethod = primaryPayment?.PaymentMethod,
            BillingAddress = MapAddress(invoice.BillingAddress),
            ShippingAddress = MapAddress(invoice.ShippingAddress),
            LineItems = lineItems,
            DeliveryMethods = deliveryMethods,
            Shipments = shipments,
            SubTotal = invoice.SubTotal,
            FormattedSubTotal = FormatAmount(invoice.SubTotal),
            Discount = invoice.Discount,
            FormattedDiscount = FormatAmount(invoice.Discount),
            Shipping = shippingTotal,
            FormattedShipping = shippingTotal <= 0m ? "Free" : FormatAmount(shippingTotal),
            Tax = invoice.Tax,
            FormattedTax = FormatAmount(invoice.Tax),
            PaymentFee = invoice.PaymentFee ?? 0m,
            FormattedPaymentFee = FormatAmount(invoice.PaymentFee ?? 0m),
            Total = invoice.Total,
            FormattedTotal = FormatAmount(invoice.Total),
            CurrencyCode = currencyCode,
            CurrencySymbol = symbol,
            PricesIncludeTax = invoice.PricesIncludeTax,
            CustomerNote = invoice.CustomerNote,
            DeliveryInstructions = isLocalPickup ? null : invoice.DeliveryInstructions,
            IsGift = invoice.IsGift,
            GiftMessage = invoice.GiftMessage,
            OrderStatusUrl = orderStatusUrl
        };
    }

    private static (string Label, string CssClass) ResolveFulfillmentStatus(List<Order> orders, bool invoiceCancelled)
    {
        if (invoiceCancelled || (orders.Count > 0 && orders.All(o => o.Status == OrderStatus.Cancelled)))
        {
            return ("Cancelled", "cancelled");
        }

        if (orders.Count == 0)
        {
            return ("Unfulfilled", "unfulfilled");
        }

        var activeShipments = orders
            .SelectMany(o => o.Shipments ?? [])
            .Where(s => s.Status != ShipmentStatus.Cancelled)
            .ToList();

        var isAllPickup = orders.All(o => o.FulfillmentType == ShipmentType.LocalPickup);

        if (orders.All(o => o.Status == OrderStatus.Completed))
        {
            return isAllPickup ? ("Picked Up", "picked-up") : ("Delivered", "delivered");
        }

        if (activeShipments.Any(s => s.Status == ShipmentStatus.ReadyForPickup))
        {
            return ("Ready for Pickup", "ready-for-pickup");
        }

        if (orders.All(o => o.Status is OrderStatus.Shipped or OrderStatus.Completed))
        {
            return ("Shipped", "shipped");
        }

        if (orders.Any(o => o.Status is OrderStatus.PartiallyShipped or OrderStatus.Shipped))
        {
            return ("Partially Shipped", "partial");
        }

        if (orders.Any(o => o.Status == OrderStatus.Processing))
        {
            return ("Preparing", "preparing");
        }

        if (orders.Any(o => o.Status == OrderStatus.AwaitingStock))
        {
            return ("Awaiting Stock", "awaiting");
        }

        return ("Order Confirmed", "unfulfilled");
    }

    private static (string Label, string CssClass) ResolvePaymentStatusBadge(InvoicePaymentStatus status, bool isCancelled)
    {
        if (isCancelled && status != InvoicePaymentStatus.Refunded)
        {
            return ("Cancelled", "cancelled");
        }

        return status switch
        {
            InvoicePaymentStatus.Paid => ("Paid", "positive"),
            InvoicePaymentStatus.PartiallyPaid => ("Partially Paid", "warning"),
            InvoicePaymentStatus.PartiallyRefunded => ("Partially Refunded", "warning"),
            InvoicePaymentStatus.Refunded => ("Refunded", "default"),
            InvoicePaymentStatus.ChargedBack => ("Disputed", "cancelled"),
            InvoicePaymentStatus.AwaitingPayment => ("Awaiting Payment", "warning"),
            _ => ("Unpaid", "warning")
        };
    }

    private static AddressDto MapAddress(Address? address)
    {
        if (address == null)
        {
            return new AddressDto();
        }

        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }

    internal static string? FormatAddressOneLine(Address? address)
    {
        if (address == null)
        {
            return null;
        }

        var parts = new[]
        {
            address.AddressOne,
            address.AddressTwo,
            address.TownCity,
            address.CountyState?.Name,
            address.PostalCode,
            address.Country
        }
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p!.Trim())
        .ToList();

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static string? SanitizeTrackingUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.ToString();
        }

        return null;
    }
}
