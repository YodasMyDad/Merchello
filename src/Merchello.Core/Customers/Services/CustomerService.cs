using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Service for managing customers.
/// </summary>
public class CustomerService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    CustomerFactory customerFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<CustomerService> logger,
    IServiceProvider? serviceProvider = null,
    IStoreContext? storeContext = null,
    IDataProtectionProvider? dataProtectionProvider = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    AuditTrailEntryFactory? auditTrailEntryFactory = null) : ICustomerService
{
    private const int SqlInClauseChunkSize = 500;
    private const string MarketingConfirmationProtectorPurpose = "Merchello.MarketingConsent.Confirm.v1";
    private const int MarketingConfirmationExpiryDays = 7;
    private static readonly SemaphoreSlim[] CustomerDeleteLocks =
        Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <inheritdoc />
    public async Task<Customer?> GetByIdAsync(Guid customerId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == customerId, ct));
        scope.Complete();
        return result;
    }

    private sealed record CustomerListMetrics(
        int OrderCount,
        int ConvertibleOrderCount,
        decimal TotalSpend,
        int CurrencyDecimalPlaces,
        DateTime? LastOrderDate,
        string? CountryCode,
        string? Country,
        string? TownCity,
        string? CurrencyCode);

    private sealed record RawCustomerInvoiceMetricRow(
        Guid CustomerId,
        decimal NetAmount,
        DateTime DateCreated,
        string SpendCurrency,
        string? BillingCountryCode,
        string? BillingCountry,
        string? BillingTownCity,
        string? ShippingCountryCode,
        string? ShippingCountry,
        string? ShippingTownCity);

    private sealed record RawCustomerAddressLocationRow(
        Guid CustomerId,
        bool IsDefault,
        DateTime DateUpdated,
        string? CountryCode,
        string? Country,
        string? TownCity);

    /// <inheritdoc />
    public async Task<CustomerListItemDto?> GetDtoByIdAsync(Guid customerId, CancellationToken ct = default)
    {
        Customer? customer;
        List<RawCustomerInvoiceMetricRow> invoiceRows;
        List<RawCustomerAddressLocationRow> addressRows;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (customer, invoiceRows, addressRows) = await scope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.Customers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == customerId, ct);

                if (found == null)
                {
                    return ((Customer?)null, new List<RawCustomerInvoiceMetricRow>(), new List<RawCustomerAddressLocationRow>());
                }

                var inv = await LoadRawInvoiceMetricRowsAsync(db, [found.Id], ct);
                var addr = await LoadRawAddressLocationRowsAsync(db, [found.Id], ct);
                return (found, inv, addr);
            });
            scope.Complete();
        }

        if (customer == null)
        {
            return null;
        }

        var metricsByCustomer = await BuildCustomerMetricsMapAsync([customer.Id], invoiceRows, addressRows, ct);
        return MapToCustomerListItemDto(customer, metricsByCustomer.GetValueOrDefault(customer.Id));
    }

    /// <inheritdoc />
    public async Task<Customer?> GetByEmailAsync(string email, CancellationToken ct = default)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Email == normalizedEmail, ct));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<Customer?> GetByMemberKeyAsync(Guid memberKey, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.MemberKey == memberKey, ct));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public Task<bool> HasCustomerHistoryAsync(Guid customerId, CancellationToken ct = default) =>
        HasCustomerHistoryCoreAsync(customerId, checkoutBasketId: null, ct);

    /// <inheritdoc />
    public Task<bool> HasCustomerHistoryOutsideCheckoutAsync(Guid customerId, Guid checkoutBasketId, CancellationToken ct = default) =>
        HasCustomerHistoryCoreAsync(customerId, checkoutBasketId == Guid.Empty ? null : checkoutBasketId, ct);

    private async Task<bool> HasCustomerHistoryCoreAsync(Guid customerId, Guid? checkoutBasketId, CancellationToken ct)
    {
        if (customerId == Guid.Empty)
        {
            return false;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var hasHistory = await scope.ExecuteWithContextAsync(async db =>
        {
            var customer = await db.Customers
                .AsNoTracking()
                .Where(c => c.Id == customerId)
                .Select(c => new
                {
                    c.TaxExempt,
                    c.HasAccountTerms,
                    c.PaymentTermsDays,
                    c.CreditLimit,
                    c.IsFlagged,
                    c.Notes,
                    c.TagsJson,
                    c.Email
                })
                .FirstOrDefaultAsync(ct);

            if (customer == null)
            {
                return false;
            }

            var hasTags = !string.IsNullOrWhiteSpace(customer.TagsJson) &&
                          !string.Equals(customer.TagsJson.Trim(), "[]", StringComparison.Ordinal);

            if (customer.TaxExempt ||
                customer.HasAccountTerms ||
                customer.PaymentTermsDays.HasValue ||
                customer.CreditLimit.HasValue ||
                customer.IsFlagged ||
                !string.IsNullOrWhiteSpace(customer.Notes) ||
                hasTags)
            {
                return true;
            }

            var invoices = db.Invoices.AsNoTracking().Where(i => i.CustomerId == customerId);
            if (checkoutBasketId is { } basketId)
            {
                // The checkout in progress creates its own unpaid invoice as soon as an embedded card form loads.
                // That invoice is this shopper's basket, not earlier history; anything paid or attempted still counts.
                invoices = invoices.Where(i => i.BasketId == null || i.BasketId != basketId || i.Payments!.Any());
            }

            if (await invoices.AnyAsync(ct))
            {
                return true;
            }

            if (await db.CustomerAddresses.AsNoTracking().AnyAsync(a => a.CustomerId == customerId, ct))
            {
                return true;
            }

            if (await db.SavedPaymentMethods.AsNoTracking().AnyAsync(pm => pm.CustomerId == customerId, ct))
            {
                return true;
            }

            if (await db.Subscriptions.AsNoTracking().AnyAsync(s => s.CustomerId == customerId, ct))
            {
                return true;
            }

            if (await db.CustomerSegmentMembers.AsNoTracking().AnyAsync(m => m.CustomerId == customerId, ct))
            {
                return true;
            }

            if (await db.DownloadLinks.AsNoTracking().AnyAsync(dl => dl.CustomerId == customerId, ct))
            {
                return true;
            }

            var normalizedEmail = customer.Email?.Trim().ToLowerInvariant();

            if (await db.GiftCards.AsNoTracking().AnyAsync(
                    gc => gc.IssuedToCustomerId == customerId ||
                          gc.PurchasedByCustomerId == customerId ||
                          (!string.IsNullOrEmpty(normalizedEmail) &&
                           gc.RecipientEmail != null &&
                           gc.RecipientEmail.ToLower() == normalizedEmail),
                    ct))
            {
                return true;
            }

            if (await db.DraftOrders.AsNoTracking().AnyAsync(
                    d => d.CustomerId == customerId ||
                         (!string.IsNullOrEmpty(normalizedEmail) &&
                          d.CustomerEmail != null &&
                          d.CustomerEmail.ToLower() == normalizedEmail),
                    ct))
            {
                return true;
            }

            var customerIdLower = customerId.ToString("D").ToLowerInvariant();
            var candidateDiscountRules = await db.Discounts
                .AsNoTracking()
                .Where(d => d.EligibilityRulesJson != null && d.EligibilityRulesJson.ToLower().Contains(customerIdLower))
                .Select(d => d.EligibilityRulesJson)
                .ToListAsync(ct);

            foreach (var rulesJson in candidateDiscountRules)
            {
                if (string.IsNullOrWhiteSpace(rulesJson))
                {
                    continue;
                }

                try
                {
                    var rules = System.Text.Json.JsonSerializer.Deserialize<List<Discounts.Models.DiscountEligibilityRule>>(rulesJson);
                    if (rules?.Any(r =>
                            r.EligibilityType == Discounts.Models.DiscountEligibilityType.SpecificCustomers &&
                            r.GetEligibilityIdsList().Contains(customerId)) == true)
                    {
                        return true;
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                    // Ignore malformed legacy JSON; fail open only for unparseable unrelated rules
                }
            }

            return false;
        });
        scope.Complete();
        return hasHistory;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Customer>> CreateAsync(CreateCustomerParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<Customer>();

        if (string.IsNullOrWhiteSpace(parameters.Email) || !IsValidEmail(parameters.Email.Trim()))
        {
            result.AddErrorMessage("A valid email address is required");
            return result;
        }

        if (parameters.PaymentTermsDays.HasValue && (parameters.PaymentTermsDays.Value < 1 || parameters.PaymentTermsDays.Value > 365))
        {
            result.AddErrorMessage("Payment terms days must be between 1 and 365");
            return result;
        }

        if (parameters.CreditLimit.HasValue && parameters.CreditLimit.Value < 0)
        {
            result.AddErrorMessage("Credit limit cannot be negative");
            return result;
        }

        // Create customer object
        var newCustomer = customerFactory.Create(parameters);

        // Publish "Before" notification - handlers can modify or cancel
        var creatingNotification = new CustomerCreatingNotification(newCustomer);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, ct))
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Customer creation cancelled");
            return result;
        }

        Customer? customer;
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            customer = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                // Check uniqueness inside the scope for better concurrency handling
                // The unique index on Email will catch any race conditions
                var normalizedEmail = newCustomer.Email.Trim().ToLowerInvariant();
                newCustomer.Email = normalizedEmail;
                var existing = await db.Customers
                    .FirstOrDefaultAsync(c => c.Email == normalizedEmail, ct);

                if (existing != null)
                {
                    result.AddErrorMessage($"Customer with email '{parameters.Email}' already exists");
                    return null;
                }

                if (newCustomer.MemberKey.HasValue)
                {
                    var memberKeyExists = await db.Customers
                        .AnyAsync(c => c.MemberKey == newCustomer.MemberKey.Value, ct);
                    if (memberKeyExists)
                    {
                        result.AddErrorMessage("A customer is already linked to this member account");
                        return null;
                    }
                }

                db.Customers.Add(newCustomer);
                if (newCustomer.AcceptsMarketing || newCustomer.MarketingOptInLevel != MarketingOptInLevel.Unknown)
                {
                    TryAddMarketingConsentAuditEntry(
                        db,
                        newCustomer,
                        previousAcceptsMarketing: false,
                        previousOptInLevel: MarketingOptInLevel.Unknown,
                        consentSource: newCustomer.MarketingConsentSource,
                        actionDescription: $"Marketing consent initialized on customer creation: {newCustomer.AcceptsMarketing} ({newCustomer.MarketingOptInLevel}).");
                }
                await db.SaveChangesAsync(ct);
                return newCustomer;
            });

            // Always complete scope on non-mutating early exit or successful write so it commits & disposes cleanly
            scope.Complete();
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            if (IsMemberKeyUniqueViolation(ex))
            {
                logger.LogWarning(ex, "Concurrent customer creation detected for MemberKey {MemberKey}", parameters.MemberKey);
                result.AddErrorMessage("A customer is already linked to this member account");
                return result;
            }

            // Race condition: another request created the customer concurrently
            logger.LogWarning(ex, "Concurrent customer creation detected for email {Email}", parameters.Email);
            result.AddErrorMessage($"Customer with email '{parameters.Email}' already exists");
            return result;
        }

        if (customer == null)
        {
            return result;
        }

        // Publish "After" notification strictly after DB scope has committed and disposed
        await notificationPublisher.PublishAsync(
            new CustomerCreatedNotification(customer), ct);

        result.ResultObject = customer;
        result.AddSuccessMessage("Customer created successfully");

        logger.LogInformation("Created customer {CustomerId} with email {Email}", customer.Id, customer.Email);
        return result;
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("IX_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsForeignKeyViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("REFERENCE constraint", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("FK_", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task<Customer> GetOrCreateByEmailAsync(
        GetOrCreateCustomerParameters parameters,
        CancellationToken ct = default)
    {
        var normalizedEmail = parameters.Email.Trim().ToLowerInvariant();
        var (requireDoubleOptIn, websiteUrl) = parameters.HonorDoubleOptIn && parameters.AcceptsMarketing
            ? await ResolveDoubleOptInSettingsAsync(ct)
            : (false, (string?)null);
        var shouldSendDoubleOptIn = false;
        Customer resultCustomer;

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            resultCustomer = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                // Try to find existing customer
                var existing = await db.Customers
                    .FirstOrDefaultAsync(c => c.Email == normalizedEmail, ct);

                if (existing != null)
                {
                    shouldSendDoubleOptIn = await ApplyGetOrCreateUpdatesAsync(
                        db,
                        existing,
                        parameters,
                        requireDoubleOptIn,
                        ct);
                    return existing;
                }

                // Create new customer
                var pendingDoubleOptIn = parameters.AcceptsMarketing && parameters.HonorDoubleOptIn && requireDoubleOptIn;
                var effectiveAcceptsMarketing = pendingDoubleOptIn ? false : parameters.AcceptsMarketing;
                var effectiveOptInLevel = pendingDoubleOptIn
                    ? MarketingOptInLevel.PendingConfirmation
                    : parameters.MarketingOptInLevel;
                var effectiveSource = !string.IsNullOrWhiteSpace(parameters.MarketingConsentSource)
                    ? parameters.MarketingConsentSource
                    : (parameters.UpdateMarketingPreference ? Constants.MarketingConsentSources.Checkout : null);

                var newCustomer = customerFactory.CreateFromEmail(
                    normalizedEmail,
                    parameters.BillingAddress,
                    effectiveAcceptsMarketing,
                    effectiveSource,
                    effectiveOptInLevel,
                    recordMarketingTimestamp: pendingDoubleOptIn || (parameters.UpdateMarketingPreference && parameters.AcceptsMarketing));
                db.Customers.Add(newCustomer);
                if (newCustomer.AcceptsMarketing || newCustomer.MarketingOptInLevel != MarketingOptInLevel.Unknown)
                {
                    TryAddMarketingConsentAuditEntry(
                        db,
                        newCustomer,
                        previousAcceptsMarketing: false,
                        previousOptInLevel: MarketingOptInLevel.Unknown,
                        consentSource: newCustomer.MarketingConsentSource,
                        actionDescription: $"Marketing consent initialized on checkout: {newCustomer.AcceptsMarketing} ({newCustomer.MarketingOptInLevel}).");
                }
                await db.SaveChangesAsync(ct);

                shouldSendDoubleOptIn = pendingDoubleOptIn;

                logger.LogInformation(
                    "Auto-created customer {CustomerId} for email {Email}, AcceptsMarketing={AcceptsMarketing}, OptInLevel={OptInLevel}",
                    newCustomer.Id,
                    normalizedEmail,
                    newCustomer.AcceptsMarketing,
                    newCustomer.MarketingOptInLevel);
                return newCustomer;
            });

            scope.Complete();
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Concurrent request created the customer for the same email; re-fetch in a fresh scope
            logger.LogWarning(ex, "Concurrent customer auto-creation detected for email {Email}; re-fetching existing customer", normalizedEmail);

            using var retryScope = efCoreScopeProvider.CreateScope();
            resultCustomer = await retryScope.ExecuteWriteWithContextAsync(async db =>
            {
                var customer = await db.Customers
                    .FirstOrDefaultAsync(c => c.Email == normalizedEmail, ct)
                    ?? throw new InvalidOperationException($"Customer with email '{normalizedEmail}' could not be retrieved after concurrent creation.");

                shouldSendDoubleOptIn = await ApplyGetOrCreateUpdatesAsync(
                    db,
                    customer,
                    parameters,
                    requireDoubleOptIn,
                    ct);
                return customer;
            });

            retryScope.Complete();
        }

        if (shouldSendDoubleOptIn)
        {
            await PublishMarketingConfirmationNotificationAsync(resultCustomer, websiteUrl, ct);
        }

        return resultCustomer;
    }

    private async Task<bool> ApplyGetOrCreateUpdatesAsync(
        MerchelloDbContext db,
        Customer existing,
        GetOrCreateCustomerParameters parameters,
        bool requireDoubleOptIn,
        CancellationToken ct)
    {
        // Never mutate GDPR-anonymized customer records
        if (existing.IsAnonymized)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var updated = false;
        var requiresConfirmationEmail = false;

        // Update name if we have newer info from billing address and current is empty
        if (parameters.BillingAddress != null && string.IsNullOrEmpty(existing.FirstName) && !string.IsNullOrEmpty(parameters.BillingAddress.Name))
        {
            var parts = parameters.BillingAddress.Name.Trim().Split(' ', 2);
            existing.FirstName = parts.Length > 0 ? parts[0] : null;
            existing.LastName = parts.Length > 1 ? parts[1] : null;
            updated = true;
        }

        // Apply explicit marketing preference changes in BOTH directions (opt-in and opt-out),
        // replacing the previous one-way ratchet while leaving existing consent untouched when omitted.
        if (parameters.UpdateMarketingPreference)
        {
            var source = NormalizeConsentSource(parameters.MarketingConsentSource)
                ?? Constants.MarketingConsentSources.Checkout;

            if (parameters.AcceptsMarketing)
            {
                if (existing.AcceptsMarketing)
                {
                    // Already actively opted in (ConfirmedOptIn, SingleOptIn, or legacy opt-in):
                    // preserve existing consent, opt-in level, timestamp, and source without
                    // downgrading to PendingConfirmation or overwriting historical audit metadata.
                }
                else if (parameters.HonorDoubleOptIn && requireDoubleOptIn)
                {
                    var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
                    var prevAccepts = existing.AcceptsMarketing;
                    var prevLevel = existing.MarketingOptInLevel;
                    existing.AcceptsMarketing = false;
                    existing.MarketingOptInLevel = MarketingOptInLevel.PendingConfirmation;
                    existing.AcceptsMarketingUpdatedAtUtc = consentNow;
                    existing.MarketingConsentSource = source;
                    updated = true;
                    requiresConfirmationEmail = true;
                    TryAddMarketingConsentAuditEntry(
                        db,
                        existing,
                        prevAccepts,
                        prevLevel,
                        source,
                        "Requested marketing double opt-in (pending email confirmation).");
                    logger.LogInformation(
                        "Customer {CustomerId} requested marketing opt-in (pending double-opt-in confirmation, source={Source})",
                        existing.Id,
                        source);
                }
                else
                {
                    var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
                    var prevAccepts = existing.AcceptsMarketing;
                    var prevLevel = existing.MarketingOptInLevel;
                    var targetLevel = parameters.MarketingOptInLevel ?? MarketingOptInLevel.SingleOptIn;

                    existing.AcceptsMarketing = true;
                    existing.AcceptsMarketingUpdatedAtUtc = consentNow;
                    existing.MarketingConsentSource = source;
                    existing.MarketingOptInLevel = targetLevel;
                    updated = true;
                    TryAddMarketingConsentAuditEntry(
                        db,
                        existing,
                        prevAccepts,
                        prevLevel,
                        source,
                        $"Opted in to marketing ({targetLevel}).");
                    logger.LogInformation(
                        "Customer {CustomerId} opted in to marketing (level={OptInLevel}, source={Source})",
                        existing.Id,
                        targetLevel,
                        source);
                }
            }
            else if (existing.AcceptsMarketing || existing.MarketingOptInLevel == MarketingOptInLevel.PendingConfirmation)
            {
                var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
                var prevAccepts = existing.AcceptsMarketing;
                var prevLevel = existing.MarketingOptInLevel;
                existing.AcceptsMarketing = false;
                existing.AcceptsMarketingUpdatedAtUtc = consentNow;
                existing.MarketingConsentSource = source;
                existing.MarketingOptInLevel = MarketingOptInLevel.Unknown;
                updated = true;
                TryAddMarketingConsentAuditEntry(
                    db,
                    existing,
                    prevAccepts,
                    prevLevel,
                    source,
                    "Explicitly opted out of marketing.");
                await PropagateOptOutToAbandonedCheckoutsAsync(db, existing.Id, existing.Email, consentNow, ct);
                logger.LogInformation(
                    "Customer {CustomerId} explicitly opted out of marketing (source={Source})",
                    existing.Id,
                    source);
            }
        }

        if (updated)
        {
            existing.DateUpdated = now;
            await db.SaveChangesAsync(ct);
        }

        return requiresConfirmationEmail;
    }

    /// <inheritdoc />
    public async Task<MarketingConsentConfirmationResult> ConfirmMarketingOptInAsync(
        string token,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new MarketingConsentConfirmationResult
            {
                Success = false,
                Status = MarketingConsentConfirmationStatus.MissingToken,
                Message = "This confirmation link is missing a valid token."
            };
        }

        var protectorProvider = dataProtectionProvider ?? serviceProvider?.GetService<IDataProtectionProvider>();
        if (protectorProvider == null)
        {
            return new MarketingConsentConfirmationResult
            {
                Success = false,
                Status = MarketingConsentConfirmationStatus.Invalid,
                Message = "Invalid or expired confirmation link."
            };
        }

        Guid customerId;
        string email;
        DateTime expiresUtc;
        long? requestedAtTicks;
        try
        {
            var protector = protectorProvider.CreateProtector(MarketingConfirmationProtectorPurpose);
            var json = protector.Unprotect(token.Trim());
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("customerId", out var idEl) ||
                !Guid.TryParse(idEl.GetString(), out customerId) ||
                customerId == Guid.Empty)
            {
                return new MarketingConsentConfirmationResult
                {
                    Success = false,
                    Status = MarketingConsentConfirmationStatus.Invalid,
                    Message = "Invalid or expired confirmation link."
                };
            }

            email = doc.RootElement.TryGetProperty("email", out var emailEl)
                ? (emailEl.GetString()?.Trim().ToLowerInvariant() ?? string.Empty)
                : string.Empty;

            if (string.IsNullOrWhiteSpace(email) ||
                !doc.RootElement.TryGetProperty("expiresUtc", out var expEl) ||
                !DateTime.TryParse(
                    expEl.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out expiresUtc))
            {
                return new MarketingConsentConfirmationResult
                {
                    Success = false,
                    Status = MarketingConsentConfirmationStatus.Invalid,
                    Message = "Invalid or expired confirmation link."
                };
            }

            requestedAtTicks = doc.RootElement.TryGetProperty("requestedAtTicks", out var ticksEl) &&
                               ticksEl.ValueKind == JsonValueKind.Number &&
                               ticksEl.TryGetInt64(out var parsedTicks)
                ? parsedTicks
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            logger.LogWarning("Rejected invalid marketing confirmation token.");
            return new MarketingConsentConfirmationResult
            {
                Success = false,
                Status = MarketingConsentConfirmationStatus.Invalid,
                Message = "Invalid or expired confirmation link."
            };
        }

        if (expiresUtc.ToUniversalTime() < DateTime.UtcNow)
        {
            return new MarketingConsentConfirmationResult
            {
                Success = false,
                Status = MarketingConsentConfirmationStatus.Expired,
                Message = "This confirmation link has expired. Please opt in again to receive a new link."
            };
        }

        Customer? updatedCustomer = null;
        var alreadyConfirmed = false;
        var notFoundOrMismatch = false;
        var superseded = false;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == customerId, ct);
                if (customer == null ||
                    customer.IsAnonymized ||
                    !string.Equals(customer.Email, email, StringComparison.OrdinalIgnoreCase))
                {
                    notFoundOrMismatch = true;
                    return false;
                }

                // Idempotent replay when already confirmed and not superseded by a newer timestamp mismatch
                if (customer.AcceptsMarketing && customer.MarketingOptInLevel == MarketingOptInLevel.ConfirmedOptIn)
                {
                    if (!requestedAtTicks.HasValue ||
                        (customer.AcceptsMarketingUpdatedAtUtc.HasValue &&
                         customer.AcceptsMarketingUpdatedAtUtc.Value.Ticks >= requestedAtTicks.Value))
                    {
                        alreadyConfirmed = true;
                        updatedCustomer = customer;
                        return true;
                    }

                    superseded = true;
                    return false;
                }

                // Strictly require PendingConfirmation AND exact requestedAtTicks match so withdrawn
                // consent or superseded links can never be replayed to re-subscribe a customer.
                if (customer.MarketingOptInLevel != MarketingOptInLevel.PendingConfirmation ||
                    !requestedAtTicks.HasValue ||
                    !customer.AcceptsMarketingUpdatedAtUtc.HasValue ||
                    customer.AcceptsMarketingUpdatedAtUtc.Value.Ticks != requestedAtTicks.Value)
                {
                    superseded = true;
                    return false;
                }

                var confirmNow = ResolveNextMarketingTimestamp(customer.AcceptsMarketingUpdatedAtUtc);
                var prevAccepts = customer.AcceptsMarketing;
                var prevLevel = customer.MarketingOptInLevel;

                customer.AcceptsMarketing = true;
                customer.MarketingOptInLevel = MarketingOptInLevel.ConfirmedOptIn;
                customer.AcceptsMarketingUpdatedAtUtc = confirmNow;
                customer.MarketingConsentSource = Constants.MarketingConsentSources.DoubleOptInConfirmation;
                customer.DateUpdated = confirmNow;

                TryAddMarketingConsentAuditEntry(
                    db,
                    customer,
                    prevAccepts,
                    prevLevel,
                    Constants.MarketingConsentSources.DoubleOptInConfirmation,
                    "Confirmed marketing double opt-in via signed email link.");

                await db.SaveChangesAsync(ct);
                updatedCustomer = customer;
                return true;
            });
            scope.Complete();
        }

        if (superseded)
        {
            return new MarketingConsentConfirmationResult
            {
                Success = false,
                Status = MarketingConsentConfirmationStatus.Superseded,
                Message = "This confirmation link is no longer valid because your marketing preferences were updated."
            };
        }

        if (notFoundOrMismatch || updatedCustomer == null)
        {
            return new MarketingConsentConfirmationResult
            {
                Success = false,
                Status = MarketingConsentConfirmationStatus.Invalid,
                Message = "Invalid or expired confirmation link."
            };
        }

        if (!alreadyConfirmed)
        {
            try
            {
                await notificationPublisher.PublishAsync(new CustomerSavedNotification(updatedCustomer), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to publish CustomerSavedNotification after double-opt-in confirmation for customer {CustomerId}", updatedCustomer.Id);
            }

            logger.LogInformation("Customer {CustomerId} confirmed marketing double opt-in", updatedCustomer.Id);
        }

        return new MarketingConsentConfirmationResult
        {
            Success = true,
            AlreadyConfirmed = alreadyConfirmed,
            Status = alreadyConfirmed
                ? MarketingConsentConfirmationStatus.AlreadyConfirmed
                : MarketingConsentConfirmationStatus.Confirmed,
            CustomerId = updatedCustomer.Id,
            Email = updatedCustomer.Email,
            MaskedEmail = MaskEmail(updatedCustomer.Email),
            Message = alreadyConfirmed
                ? "Your marketing subscription is already confirmed."
                : "Thank you! Your marketing subscription has been confirmed."
        };
    }

    /// <inheritdoc />
    public async Task<CrudResult<Customer>> ResendMarketingConfirmationAsync(Guid customerId, CancellationToken ct = default)
    {
        var result = new CrudResult<Customer>();
        var (_, websiteUrl) = await ResolveDoubleOptInSettingsAsync(ct);

        Customer? updatedCustomer;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updatedCustomer = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var toUpdate = await db.Customers.FirstOrDefaultAsync(c => c.Id == customerId, ct);
                if (toUpdate == null)
                {
                    result.AddErrorMessage("Customer not found.");
                    return null;
                }

                if (toUpdate.IsAnonymized)
                {
                    result.AddErrorMessage("Cannot resend marketing confirmation for an anonymized customer.");
                    return null;
                }

                if (toUpdate.AcceptsMarketing)
                {
                    result.AddErrorMessage("Customer is already subscribed to marketing.");
                    return null;
                }

                if (toUpdate.MarketingOptInLevel != MarketingOptInLevel.PendingConfirmation)
                {
                    result.AddErrorMessage("Customer does not have a pending marketing confirmation.");
                    return null;
                }

                var resendNow = ResolveNextMarketingTimestamp(toUpdate.AcceptsMarketingUpdatedAtUtc);
                toUpdate.AcceptsMarketingUpdatedAtUtc = resendNow;
                toUpdate.DateUpdated = resendNow;

                TryAddMarketingConsentAuditEntry(
                    db,
                    toUpdate,
                    toUpdate.AcceptsMarketing,
                    toUpdate.MarketingOptInLevel,
                    toUpdate.MarketingConsentSource,
                    "Re-issued marketing double-opt-in confirmation link (previous links superseded).");

                await db.SaveChangesAsync(ct);
                return toUpdate;
            });
            scope.Complete();
        }

        if (updatedCustomer == null)
        {
            return result;
        }

        await PublishMarketingConfirmationNotificationAsync(updatedCustomer, websiteUrl, ct);

        result.ResultObject = updatedCustomer;
        result.AddSuccessMessage("Marketing confirmation email sent.");
        logger.LogInformation("Resent marketing confirmation email for customer {CustomerId}", updatedCustomer.Id);
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Customer>> UpdateAsync(UpdateCustomerParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<Customer>();

        var (requireDoubleOptIn, websiteUrl) = parameters.HonorDoubleOptIn && parameters.AcceptsMarketing == true
            ? await ResolveDoubleOptInSettingsAsync(ct)
            : (false, (string?)null);
        var shouldSendDoubleOptIn = false;

        // First, fetch the customer to validate and publish notification
        Customer? existing;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            existing = await readScope.ExecuteWithContextAsync(async db =>
                await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == parameters.Id, ct));
            readScope.Complete();
        }

        if (existing == null)
        {
            result.AddErrorMessage("Customer not found");
            return result;
        }

        if (existing.IsAnonymized)
        {
            result.AddErrorMessage("Cannot update an anonymized customer");
            return result;
        }

        // Apply requested updates onto the candidate customer before publishing "Before" notification
        // so handlers inspect the proposed state and their modifications are preserved when saving.
        if (!string.IsNullOrWhiteSpace(parameters.Email))
        {
            existing.Email = parameters.Email.Trim().ToLowerInvariant();
        }

        if (parameters.FirstName != null) existing.FirstName = parameters.FirstName;
        if (parameters.LastName != null) existing.LastName = parameters.LastName;
        if (parameters.Phone != null) existing.Phone = string.IsNullOrWhiteSpace(parameters.Phone) ? null : parameters.Phone.Trim();
        if (parameters.Notes != null) existing.Notes = string.IsNullOrWhiteSpace(parameters.Notes) ? null : parameters.Notes.Trim();
        if (parameters.TaxExempt.HasValue) existing.TaxExempt = parameters.TaxExempt.Value;
        if (parameters.ClearTaxExemptionNumber)
        {
            existing.TaxExemptionNumber = null;
        }
        else if (parameters.TaxExemptionNumber != null)
        {
            existing.TaxExemptionNumber = string.IsNullOrWhiteSpace(parameters.TaxExemptionNumber)
                ? null
                : parameters.TaxExemptionNumber.Trim();
        }
        if (parameters.ClearPreferredCulture)
        {
            existing.PreferredCulture = null;
        }
        else if (parameters.PreferredCulture != null)
        {
            var trimmedCulture = parameters.PreferredCulture.Trim();
            existing.PreferredCulture = trimmedCulture.Length == 0
                ? null
                : (trimmedCulture.Length > 20 ? trimmedCulture[..20] : trimmedCulture);
        }
        if (parameters.IsFlagged.HasValue) existing.IsFlagged = parameters.IsFlagged.Value;
        if (parameters.AcceptsMarketing.HasValue)
        {
            var source = NormalizeConsentSource(parameters.MarketingConsentSource);

            if (parameters.AcceptsMarketing.Value)
            {
                if (existing.AcceptsMarketing)
                {
                    // Already actively opted in (SingleOptIn, ConfirmedOptIn, or legacy opt-in):
                    // preserve existing consent without downgrading to PendingConfirmation.
                    if (parameters.MarketingOptInLevel.HasValue &&
                        existing.MarketingOptInLevel != parameters.MarketingOptInLevel.Value)
                    {
                        var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
                        existing.MarketingOptInLevel = parameters.MarketingOptInLevel.Value;
                        existing.AcceptsMarketingUpdatedAtUtc = consentNow;
                        existing.MarketingConsentSource = source ?? existing.MarketingConsentSource;
                    }
                }
                else if (parameters.HonorDoubleOptIn && requireDoubleOptIn)
                {
                    var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
                    existing.AcceptsMarketing = false;
                    existing.MarketingOptInLevel = MarketingOptInLevel.PendingConfirmation;
                    existing.AcceptsMarketingUpdatedAtUtc = consentNow;
                    existing.MarketingConsentSource = source ?? existing.MarketingConsentSource;
                    shouldSendDoubleOptIn = true;
                }
                else
                {
                    var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
                    var targetLevel = parameters.MarketingOptInLevel ?? MarketingOptInLevel.SingleOptIn;
                    existing.AcceptsMarketing = true;
                    existing.AcceptsMarketingUpdatedAtUtc = consentNow;
                    existing.MarketingConsentSource = source ?? existing.MarketingConsentSource;
                    existing.MarketingOptInLevel = targetLevel;
                }
            }
            else if (existing.AcceptsMarketing ||
                     parameters.CancelPendingMarketingConfirmation ||
                     parameters.MarketingOptInLevel.HasValue)
            {
                var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
                existing.AcceptsMarketing = false;
                existing.AcceptsMarketingUpdatedAtUtc = consentNow;
                existing.MarketingConsentSource = source ?? existing.MarketingConsentSource;
                existing.MarketingOptInLevel = parameters.MarketingOptInLevel ?? MarketingOptInLevel.Unknown;
            }
        }
        else if (parameters.CancelPendingMarketingConfirmation &&
                 existing.MarketingOptInLevel == MarketingOptInLevel.PendingConfirmation)
        {
            var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
            existing.AcceptsMarketing = false;
            existing.AcceptsMarketingUpdatedAtUtc = consentNow;
            existing.MarketingConsentSource = NormalizeConsentSource(parameters.MarketingConsentSource) ?? existing.MarketingConsentSource;
            existing.MarketingOptInLevel = MarketingOptInLevel.Unknown;
        }
        else if (parameters.MarketingOptInLevel.HasValue)
        {
            var consentNow = ResolveNextMarketingTimestamp(existing.AcceptsMarketingUpdatedAtUtc);
            existing.MarketingOptInLevel = parameters.MarketingOptInLevel.Value;
            existing.AcceptsMarketingUpdatedAtUtc = consentNow;
            if (!string.IsNullOrWhiteSpace(parameters.MarketingConsentSource))
            {
                existing.MarketingConsentSource = NormalizeConsentSource(parameters.MarketingConsentSource);
            }
        }

        if (parameters.ClearMemberKey)
        {
            existing.MemberKey = null;
        }
        else if (parameters.MemberKey.HasValue)
        {
            existing.MemberKey = parameters.MemberKey;
        }

        if (parameters.HasAccountTerms.HasValue) existing.HasAccountTerms = parameters.HasAccountTerms.Value;

        if (parameters.ClearPaymentTermsDays)
        {
            existing.PaymentTermsDays = null;
        }
        else if (parameters.PaymentTermsDays.HasValue)
        {
            existing.PaymentTermsDays = parameters.PaymentTermsDays;
        }

        if (parameters.ClearCreditLimit)
        {
            existing.CreditLimit = null;
        }
        else if (parameters.CreditLimit.HasValue)
        {
            existing.CreditLimit = parameters.CreditLimit;
        }

        if (parameters.Tags != null)
        {
            var newTags = parameters.Tags
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrEmpty(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            existing.SetTags(newTags);
        }

        // Validate proposed fields before publishing CustomerSavingNotification (parity with CreateAsync)
        if (string.IsNullOrWhiteSpace(existing.Email) || !IsValidEmail(existing.Email.Trim()))
        {
            result.AddErrorMessage("A valid email address is required");
            return result;
        }

        if (existing.PaymentTermsDays.HasValue && (existing.PaymentTermsDays.Value < 1 || existing.PaymentTermsDays.Value > 365))
        {
            result.AddErrorMessage("Payment terms days must be between 1 and 365");
            return result;
        }

        if (existing.CreditLimit.HasValue && existing.CreditLimit.Value < 0)
        {
            result.AddErrorMessage("Credit limit cannot be negative");
            return result;
        }

        // Publish "Before" notification - handlers can modify or cancel
        var savingNotification = new CustomerSavingNotification(existing);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, ct))
        {
            result.AddErrorMessage(savingNotification.CancelReason ?? "Customer update cancelled");
            return result;
        }

        if (string.IsNullOrWhiteSpace(existing.Email) || !IsValidEmail(existing.Email.Trim()))
        {
            result.AddErrorMessage("A valid email address is required");
            return result;
        }

        if (existing.PaymentTermsDays.HasValue && (existing.PaymentTermsDays.Value < 1 || existing.PaymentTermsDays.Value > 365))
        {
            result.AddErrorMessage("Payment terms days must be between 1 and 365");
            return result;
        }

        if (existing.CreditLimit.HasValue && existing.CreditLimit.Value < 0)
        {
            result.AddErrorMessage("Credit limit cannot be negative");
            return result;
        }

        existing.Email = existing.Email.Trim().ToLowerInvariant();

        Customer? customer;
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            customer = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var toUpdate = await db.Customers.FirstOrDefaultAsync(c => c.Id == parameters.Id, ct);
                if (toUpdate == null)
                {
                    result.AddErrorMessage("Customer not found");
                    return null;
                }

                // Re-check inside write transaction so concurrent GDPR erasure cannot be overwritten
                if (toUpdate.IsAnonymized)
                {
                    result.AddErrorMessage("Cannot update an anonymized customer");
                    return null;
                }

                var emailChanged = !string.Equals(existing.Email, toUpdate.Email, StringComparison.OrdinalIgnoreCase);
                var memberLinkedNow = !toUpdate.MemberKey.HasValue && existing.MemberKey.HasValue;

                // Handle email update with uniqueness check
                if (existing.Email != toUpdate.Email)
                {
                    var emailExists = await db.Customers.AnyAsync(
                        c => c.Email == existing.Email && c.Id != parameters.Id, ct);
                    if (emailExists)
                    {
                        result.AddErrorMessage($"A customer with email '{existing.Email}' already exists");
                        return null;
                    }
                    toUpdate.Email = existing.Email;
                }

                // Handle MemberKey update with uniqueness check
                if (existing.MemberKey.HasValue && existing.MemberKey != toUpdate.MemberKey)
                {
                    var memberKeyExists = await db.Customers.AnyAsync(
                        c => c.MemberKey == existing.MemberKey.Value && c.Id != parameters.Id, ct);
                    if (memberKeyExists)
                    {
                        result.AddErrorMessage("A customer is already linked to this member account");
                        return null;
                    }
                }

                if (emailChanged || memberLinkedNow)
                {
                    var removedActivationNonce = toUpdate.ExtendedData.Remove(Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash);
                    var removedActivationExpiry = toUpdate.ExtendedData.Remove(Constants.ExtendedDataKeys.CustomerAccountActivationInviteExpiresAtUtc);
                    if (removedActivationNonce || removedActivationExpiry)
                    {
                        db.Entry(toUpdate).Property(c => c.ExtendedData).IsModified = true;
                    }
                }

                var previousAcceptsMarketing = toUpdate.AcceptsMarketing;
                var previousOptInLevel = toUpdate.MarketingOptInLevel;

                // Copy all finalized fields (including any CustomerSavingNotification handler edits and tags)
                toUpdate.FirstName = existing.FirstName;
                toUpdate.LastName = existing.LastName;
                toUpdate.Phone = existing.Phone;
                toUpdate.Notes = existing.Notes;
                toUpdate.TaxExempt = existing.TaxExempt;
                toUpdate.TaxExemptionNumber = existing.TaxExemptionNumber;
                toUpdate.PreferredCulture = existing.PreferredCulture;
                toUpdate.IsFlagged = existing.IsFlagged;
                toUpdate.AcceptsMarketing = existing.AcceptsMarketing;
                toUpdate.AcceptsMarketingUpdatedAtUtc = existing.AcceptsMarketingUpdatedAtUtc;
                toUpdate.MarketingConsentSource = existing.MarketingConsentSource;
                toUpdate.MarketingOptInLevel = existing.MarketingOptInLevel;
                toUpdate.MemberKey = existing.MemberKey;
                toUpdate.HasAccountTerms = existing.HasAccountTerms;
                toUpdate.PaymentTermsDays = existing.PaymentTermsDays;
                toUpdate.CreditLimit = existing.CreditLimit;
                toUpdate.TagsJson = existing.TagsJson;
                toUpdate.DateUpdated = DateTime.UtcNow;

                if (previousAcceptsMarketing != toUpdate.AcceptsMarketing ||
                    previousOptInLevel != toUpdate.MarketingOptInLevel)
                {
                    TryAddMarketingConsentAuditEntry(
                        db,
                        toUpdate,
                        previousAcceptsMarketing,
                        previousOptInLevel,
                        toUpdate.MarketingConsentSource,
                        $"Marketing consent changed: {previousAcceptsMarketing} ({previousOptInLevel}) -> {toUpdate.AcceptsMarketing} ({toUpdate.MarketingOptInLevel}).");

                    if ((previousAcceptsMarketing || previousOptInLevel == MarketingOptInLevel.PendingConfirmation) &&
                        !toUpdate.AcceptsMarketing &&
                        toUpdate.MarketingOptInLevel == MarketingOptInLevel.Unknown)
                    {
                        await PropagateOptOutToAbandonedCheckoutsAsync(
                            db,
                            toUpdate.Id,
                            toUpdate.Email,
                            toUpdate.AcceptsMarketingUpdatedAtUtc ?? DateTime.UtcNow,
                            ct);
                    }
                }

                await db.SaveChangesAsync(ct);
                return toUpdate;
            });

            scope.Complete();
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            if (IsMemberKeyUniqueViolation(ex))
            {
                logger.LogWarning(ex, "Concurrent customer MemberKey update detected for customer {CustomerId}", parameters.Id);
                result.AddErrorMessage("A customer is already linked to this member account");
                return result;
            }

            logger.LogWarning(ex, "Concurrent customer email update detected for customer {CustomerId}", parameters.Id);
            result.AddErrorMessage($"A customer with email '{existing.Email}' already exists");
            return result;
        }

        if (customer != null)
        {
            // Publish "After" notification
            await notificationPublisher.PublishAsync(new CustomerSavedNotification(customer), ct);

            if (shouldSendDoubleOptIn)
            {
                await PublishMarketingConfirmationNotificationAsync(customer, websiteUrl, ct);
            }

            result.ResultObject = customer;
            result.AddSuccessMessage("Customer updated successfully");
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteAsync(Guid customerId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        var deleteLock = CustomerDeleteLocks[(customerId.GetHashCode() & int.MaxValue) % CustomerDeleteLocks.Length];
        await deleteLock.WaitAsync(ct);
        try
        {
        // First, fetch the customer and check financial/legal ledger blockers
        Customer? customer;
        List<string> blockers;
        List<Guid> savedPaymentMethodIds;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (customer, blockers, savedPaymentMethodIds) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId, ct);
                if (found == null)
                {
                    return ((Customer?)null, new List<string>(), new List<Guid>());
                }

                var foundBlockers = await GetDeleteBlockersAsync(db, customerId, found.Email, ct);
                var methodIds = foundBlockers.Count == 0
                    ? await db.SavedPaymentMethods
                        .AsNoTracking()
                        .Where(m => m.CustomerId == customerId)
                        .Select(m => m.Id)
                        .ToListAsync(ct)
                    : [];

                return (found, foundBlockers, methodIds);
            });
            readScope.Complete();
        }

        if (customer == null)
        {
            result.AddErrorMessage("Customer not found");
            return result;
        }

        if (blockers.Count > 0)
        {
            result.AddErrorMessage(
                $"Cannot delete customer because they have existing {string.Join(", ", blockers)}. Use GDPR Erasure / Anonymization instead.");
            return result;
        }

        // Publish "Before" notification - handlers can cancel
        var deletingNotification = new CustomerDeletingNotification(customer);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, ct))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Customer deletion cancelled");
            return result;
        }

        // Re-check financial/legal blockers immediately BEFORE revoking any vaulted payment methods externally
        // so concurrent orders/subscriptions/drafts created before revocation do not lose vaulted cards.
        if (savedPaymentMethodIds.Count > 0)
        {
            using (var recheckScope = efCoreScopeProvider.CreateScope())
            {
                var (recheckedCustomer, recheckedBlockers, latestMethodIds) = await recheckScope.ExecuteWithContextAsync(async db =>
                {
                    var found = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId, ct);
                    if (found == null)
                    {
                        return ((Customer?)null, new List<string>(), new List<Guid>());
                    }

                    var foundBlockers = await GetDeleteBlockersAsync(db, customerId, found.Email, ct);
                    var methodIds = foundBlockers.Count == 0
                        ? await db.SavedPaymentMethods
                            .AsNoTracking()
                            .Where(m => m.CustomerId == customerId)
                            .Select(m => m.Id)
                            .ToListAsync(ct)
                        : [];

                    return (found, foundBlockers, methodIds);
                });
                recheckScope.Complete();

                if (recheckedCustomer == null)
                {
                    result.AddErrorMessage("Customer not found");
                    return result;
                }

                if (recheckedBlockers.Count > 0)
                {
                    result.AddErrorMessage(
                        $"Cannot delete customer because they have existing {string.Join(", ", recheckedBlockers)}. Use GDPR Erasure / Anonymization instead.");
                    return result;
                }

                savedPaymentMethodIds = latestMethodIds;
            }
        }

        // Revoke vaulted payment methods at providers BEFORE deleting the customer row
        // (resolved lazily from IServiceProvider to avoid circular DI with SavedPaymentMethodService -> ICustomerService)
        var savedPaymentMethodService = savedPaymentMethodIds.Count > 0
            ? serviceProvider?.GetService<ISavedPaymentMethodService>()
            : null;
        if (savedPaymentMethodService != null && savedPaymentMethodIds.Count > 0)
        {
            foreach (var methodId in savedPaymentMethodIds)
            {
                var revokeResult = await savedPaymentMethodService.DeleteAsync(methodId, ct);
                if (!revokeResult.Success)
                {
                    logger.LogWarning(
                        "Failed to revoke saved payment method {MethodId} while deleting customer {CustomerId}: {Errors}",
                        methodId,
                        customerId,
                        string.Join("; ", revokeResult.Messages.Select(m => m.Message)));
                }
            }
        }

        // Capture customer for after-notification (before deletion)
        var deletedCustomer = customer;
        List<Guid> deletedDeliveryIds = [];
        HashSet<string> customUploadTokensToDelete = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reviewPhotoTokensToDelete = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> dataSyncArtifactPathsToDelete = new(StringComparer.OrdinalIgnoreCase);
        var customLineItemFileService = serviceProvider?.GetService<Checkout.Services.Interfaces.ICustomLineItemFileService>();
        var reviewPhotoService = serviceProvider?.GetService<IReviewPhotoService>();
        var dataSyncArtifactService = serviceProvider?.GetService<IDataSyncArtifactService>();
        var memberPrivacyService = serviceProvider?.GetService<ICustomerMemberPrivacyService>();

        bool deleted;
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            deleted = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var toDelete = await db.Customers.FirstOrDefaultAsync(c => c.Id == customerId, ct);
                if (toDelete == null) return false;

                var txBlockers = await GetDeleteBlockersAsync(db, customerId, toDelete.Email, ct);
                if (txBlockers.Count > 0)
                {
                    result.AddErrorMessage(
                        $"Cannot delete customer because they have existing {string.Join(", ", txBlockers)}. Use GDPR Erasure / Anonymization instead.");
                    return false;
                }

                var normalizedEmail = toDelete.Email.Trim().ToLowerInvariant();
                var historicalEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(toDelete.Email))
                {
                    historicalEmails.Add(toDelete.Email.Trim());
                }
                await CustomerPrivacyService.HarvestCustomerOwnedHistoricalEmailsAsync(db, customerId, [customerId], historicalEmails, ct);
                var normalizedHistoricalEmails = historicalEmails
                    .Select(e => e.ToLowerInvariant())
                    .Where(e => !string.IsNullOrWhiteSpace(e) && !e.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var emailSearchVariants = CustomerPrivacyService.BuildEmailSearchVariants(normalizedHistoricalEmails);
                var isSqlServer = !db.Database.IsSqlite();

                // Clean up all unenforced customer references so zero orphan rows remain
                var segmentMembers = await db.CustomerSegmentMembers
                    .Where(m => m.CustomerId == customerId)
                    .ToListAsync(ct);
                if (segmentMembers.Count > 0)
                {
                    db.CustomerSegmentMembers.RemoveRange(segmentMembers);
                }

                var basketsById = (await db.Baskets
                        .Where(b => b.CustomerId == customerId)
                        .ToListAsync(ct))
                    .ToDictionary(b => b.Id);

                if (normalizedHistoricalEmails.Count > 0)
                {
                    var guestBaskets = await CustomerPrivacyService.FindEmailMatchedGuestBasketsAsync(
                        db,
                        normalizedHistoricalEmails,
                        asNoTracking: false,
                        ct);
                    foreach (var guestBasket in guestBaskets)
                    {
                        basketsById.TryAdd(guestBasket.Id, guestBasket);
                    }
                }

                var baskets = basketsById.Values.ToList();
                var basketIds = baskets.Select(b => b.Id).ToList();

                var abandonedCheckouts = await db.AbandonedCheckouts
                    .Where(a => a.CustomerId == customerId ||
                                (a.BasketId.HasValue && basketIds.Contains(a.BasketId.Value)) ||
                                (a.Email != null && normalizedHistoricalEmails.Contains(a.Email.ToLower())))
                    .ToListAsync(ct);
                var abandonedIds = abandonedCheckouts.Select(a => a.Id).ToList();
                if (abandonedCheckouts.Count > 0)
                {
                    foreach (var abandoned in abandonedCheckouts)
                    {
                        if (abandoned.BasketId.HasValue && !basketsById.ContainsKey(abandoned.BasketId.Value))
                        {
                            var linkedBasket = await db.Baskets.FirstOrDefaultAsync(b => b.Id == abandoned.BasketId.Value, ct);
                            if (linkedBasket != null)
                            {
                                basketsById.TryAdd(linkedBasket.Id, linkedBasket);
                                baskets.Add(linkedBasket);
                                basketIds.Add(linkedBasket.Id);
                            }
                        }

                        abandoned.BasketId = null;
                    }

                    db.AbandonedCheckouts.RemoveRange(abandonedCheckouts);
                }

                if (baskets.Count > 0)
                {
                    if (customLineItemFileService != null)
                    {
                        foreach (var basket in baskets)
                        {
                            CollectUploadTokens(basket.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                            foreach (var li in basket.LineItems ?? [])
                            {
                                CollectUploadTokens(li.CustomPropertiesJson, customLineItemFileService, customUploadTokensToDelete);
                            }
                        }
                    }

                    db.Baskets.RemoveRange(baskets);
                }

                // Clean up UCP/Protocol sessions and idempotency records linked to baskets or historical emails
                var protocolSessionsById = new Dictionary<Guid, Protocols.Models.ProtocolSession>();
                if (basketIds.Count > 0)
                {
                    var basketProtocolSessions = await db.ProtocolSessions
                        .Where(ps => ps.LinkedCartId.HasValue && basketIds.Contains(ps.LinkedCartId.Value))
                        .ToListAsync(ct);
                    foreach (var ps in basketProtocolSessions)
                    {
                        protocolSessionsById.TryAdd(ps.Id, ps);
                    }
                }
                foreach (var emailVariant in emailSearchVariants)
                {
                    var emailProtocolSessions = await db.ProtocolSessions
                        .Where(ps => ps.StateJson != null && ps.StateJson.ToLower().Contains(emailVariant))
                        .ToListAsync(ct);
                    foreach (var ps in emailProtocolSessions)
                    {
                        protocolSessionsById.TryAdd(ps.Id, ps);
                    }
                }
                if (protocolSessionsById.Count > 0)
                {
                    db.ProtocolSessions.RemoveRange(protocolSessionsById.Values);
                }

                var idempotencyById = new Dictionary<Guid, Protocols.Models.ProtocolIdempotencyRecord>();
                foreach (var emailVariant in emailSearchVariants)
                {
                    var emailIdemp = await db.ProtocolIdempotencyRecords
                        .Where(r => r.ResponseBody != null && r.ResponseBody.ToLower().Contains(emailVariant))
                        .ToListAsync(ct);
                    foreach (var rec in emailIdemp)
                    {
                        idempotencyById.TryAdd(rec.Id, rec);
                    }
                }
                foreach (var rec in idempotencyById.Values)
                {
                    rec.ResponseBody = "[Redacted]";
                }

                var downloadLinks = await db.DownloadLinks
                    .Where(dl => dl.CustomerId == customerId)
                    .ToListAsync(ct);
                if (downloadLinks.Count > 0)
                {
                    db.DownloadLinks.RemoveRange(downloadLinks);
                }

                var originalFullName = $"{toDelete.FirstName} {toDelete.LastName}".Trim();
                var anonEmail = $"deleted-{customerId:N}@deleted.invalid";
                var scrubbedAtUtc = DateTime.UtcNow;
                var redactionEmails = historicalEmails.ToList();

                var productReviews = await db.ProductReviews
                    .Where(r => r.CustomerId == customerId ||
                                (r.AuthorEmail != null && normalizedHistoricalEmails.Contains(r.AuthorEmail.ToLower())))
                    .ToListAsync(ct);
                var productReviewIds = productReviews.Select(r => r.Id).ToList();
                foreach (var review in productReviews)
                {
                    review.CustomerId = null;
                    review.AuthorEmail = null;
                    review.AuthorName = "Anonymous";
                    review.ReviewerLocation = null;
                    if (!string.IsNullOrWhiteSpace(review.Title))
                    {
                        review.Title = CustomerPrivacyService.RedactCustomerTokens(review.Title, redactionEmails, originalFullName);
                    }

                    if (!string.IsNullOrWhiteSpace(review.Body))
                    {
                        review.Body = CustomerPrivacyService.RedactCustomerTokens(review.Body, redactionEmails, originalFullName) ?? string.Empty;
                    }

                    if (!string.IsNullOrWhiteSpace(review.MerchantReply))
                    {
                        review.MerchantReply = CustomerPrivacyService.RedactCustomerTokens(review.MerchantReply, redactionEmails, originalFullName);
                    }

                    if (!string.IsNullOrWhiteSpace(review.PhotosJson))
                    {
                        var photos = reviewPhotoService != null
                            ? reviewPhotoService.ParsePhotosJson(review.PhotosJson)
                            : CustomerPrivacyService.ParseReviewPhotosFallback(review.PhotosJson);
                        foreach (var photo in photos)
                        {
                            if (!string.IsNullOrWhiteSpace(photo.StorageToken))
                            {
                                reviewPhotoTokensToDelete.Add(photo.StorageToken.Trim());
                            }
                        }

                        review.PhotosJson = null;
                    }

                    review.ExtendedData = [];
                    review.IsAnonymized = true;
                    review.DateUpdatedUtc = scrubbedAtUtc;
                }

                var reviewInvitations = await db.ReviewInvitations
                    .Where(i => i.CustomerId == customerId ||
                                normalizedHistoricalEmails.Contains(i.CustomerEmail.ToLower()))
                    .ToListAsync(ct);
                var reviewInvitationIds = reviewInvitations.Select(i => i.Id).ToList();
                foreach (var invitation in reviewInvitations)
                {
                    invitation.CustomerId = null;
                    invitation.CustomerEmail = anonEmail;
                    invitation.CustomerName = "Anonymous";
                    invitation.TokenHash = $"erased-{invitation.Id:N}";
                    invitation.LastError = null;
                    if (invitation.Status is ReviewInvitationStatus.Scheduled or ReviewInvitationStatus.Sent)
                    {
                        invitation.Status = ReviewInvitationStatus.Cancelled;
                    }
                }

                var backInStockSubscriptions = await db.BackInStockSubscriptions
                    .Where(b => b.CustomerId == customerId ||
                                normalizedHistoricalEmails.Contains(b.NormalizedEmail))
                    .ToListAsync(ct);
                var backInStockIds = backInStockSubscriptions.Select(b => b.Id).ToList();
                if (backInStockSubscriptions.Count > 0)
                {
                    db.BackInStockSubscriptions.RemoveRange(backInStockSubscriptions);
                }

                // Scrub AuditTrailEntries for this customer (including ExtendedData) so no PII persists after hard-delete
                var matchedAuditIds = (await db.AuditTrailEntries.AsNoTracking()
                        .Where(e =>
                            (e.EntityType == "Customer" && e.EntityId == customerId) ||
                            (e.ParentEntityType == "Customer" && e.ParentEntityId == customerId))
                        .Select(e => e.Id)
                        .ToListAsync(ct))
                    .ToHashSet();

                foreach (var emailVariant in emailSearchVariants)
                {
                    var emailAuditIds = await db.AuditTrailEntries.AsNoTracking()
                        .Where(e =>
                            (e.EntityReference != null && e.EntityReference.ToLower().Contains(emailVariant)) ||
                            (e.UserEmail != null && e.UserEmail.ToLower().Contains(emailVariant)) ||
                            (e.UserName != null && e.UserName.ToLower().Contains(emailVariant)) ||
                            (e.OldValue != null && e.OldValue.ToLower().Contains(emailVariant)) ||
                            (e.NewValue != null && e.NewValue.ToLower().Contains(emailVariant)) ||
                            (e.ChangesJson != null && e.ChangesJson.ToLower().Contains(emailVariant)) ||
                            (e.ActionDescription != null && e.ActionDescription.ToLower().Contains(emailVariant)))
                        .Select(e => e.Id)
                        .ToListAsync(ct);
                    foreach (var id in emailAuditIds)
                    {
                        matchedAuditIds.Add(id);
                    }
                }

                foreach (var email in normalizedHistoricalEmails)
                {
                    var rawLikePattern = CustomerPrivacyService.BuildSqlLikeContainsPattern(email, isSqlServer);
                    var jsonLikePattern = CustomerPrivacyService.BuildSqlLikeContainsPattern(
                        CustomerPrivacyService.GetJsonEncodedLowerToken(email),
                        isSqlServer);
                    var extAuditQuery = string.Equals(rawLikePattern, jsonLikePattern, StringComparison.Ordinal)
                        ? db.AuditTrailEntries.FromSqlRaw(
                            "SELECT * FROM merchelloAuditTrailEntries WHERE ExtendedData IS NOT NULL AND LOWER(ExtendedData) LIKE {0} ESCAPE '\\'",
                            rawLikePattern)
                        : db.AuditTrailEntries.FromSqlRaw(
                            "SELECT * FROM merchelloAuditTrailEntries WHERE ExtendedData IS NOT NULL AND (LOWER(ExtendedData) LIKE {0} ESCAPE '\\' OR LOWER(ExtendedData) LIKE {1} ESCAPE '\\')",
                            rawLikePattern,
                            jsonLikePattern);

                    var extAuditCandidates = await extAuditQuery
                        .AsNoTracking()
                        .Select(e => new { e.Id, e.ExtendedData })
                        .ToListAsync(ct);
                    foreach (var candidate in extAuditCandidates)
                    {
                        if (CustomerPrivacyService.ExtendedDataContainsAnyToken(candidate.ExtendedData, emailSearchVariants))
                        {
                            matchedAuditIds.Add(candidate.Id);
                        }
                    }
                }

                var auditEntries = matchedAuditIds.Count > 0
                    ? await db.AuditTrailEntries
                        .Where(e => matchedAuditIds.Contains(e.Id))
                        .ToListAsync(ct)
                    : [];
                foreach (var entry in auditEntries)
                {
                    var isDirectCustomerEntry =
                        (entry.EntityType == "Customer" && entry.EntityId == customerId) ||
                        (entry.ParentEntityType == "Customer" && entry.ParentEntityId == customerId);

                    var redactedUserEmail = CustomerPrivacyService.RedactCustomerTokens(entry.UserEmail, redactionEmails, originalFullName);
                    var redactedUserName = CustomerPrivacyService.RedactCustomerTokens(entry.UserName, redactionEmails, originalFullName);

                    if (isDirectCustomerEntry)
                    {
                        entry.EntityReference = anonEmail;
                        entry.OldValue = null;
                        entry.NewValue = null;
                        entry.ChangesJson = null;
                        entry.ActionDescription = "[GDPR Redacted]";
                        entry.UserEmail = redactedUserEmail;
                        entry.UserName = redactedUserName;
                        entry.IpAddress = null;
                        entry.UserAgent = null;
                        entry.ExtendedData = [];
                    }
                    else
                    {
                        entry.EntityReference = CustomerPrivacyService.RedactCustomerTokens(entry.EntityReference, redactionEmails, originalFullName);
                        entry.OldValue = CustomerPrivacyService.RedactCustomerTokens(entry.OldValue, redactionEmails, originalFullName);
                        entry.NewValue = CustomerPrivacyService.RedactCustomerTokens(entry.NewValue, redactionEmails, originalFullName);
                        entry.ChangesJson = CustomerPrivacyService.RedactCustomerTokens(entry.ChangesJson, redactionEmails, originalFullName);
                        entry.ActionDescription = CustomerPrivacyService.RedactCustomerTokens(entry.ActionDescription, redactionEmails, originalFullName);
                        entry.UserEmail = redactedUserEmail;
                        entry.UserName = redactedUserName;
                        if (entry.ExtendedData is { Count: > 0 })
                        {
                            entry.ExtendedData = CustomerPrivacyService.ScrubPiiExtendedData(entry.ExtendedData, redactionEmails, originalFullName);
                        }
                    }
                }

                var discountUsages = await db.DiscountUsages
                    .Where(du => du.CustomerId == customerId)
                    .ToListAsync(ct);
                foreach (var usage in discountUsages)
                {
                    usage.CustomerId = null;
                }

                var redeemedCouponCodes = await db.DiscountCouponCodes
                    .Where(c => c.RedeemedByCustomerId == customerId)
                    .ToListAsync(ct);
                foreach (var coupon in redeemedCouponCodes)
                {
                    coupon.RedeemedByCustomerId = null;
                }

                var upsellEvents = await db.UpsellEvents
                    .Where(ue => ue.CustomerId == customerId)
                    .ToListAsync(ct);
                foreach (var upsellEvent in upsellEvents)
                {
                    upsellEvent.CustomerId = null;
                    upsellEvent.BasketId = null;
                }

                // Detach zero-balance gift card references, scrub recipient PII & ExtendedData, and redact transaction descriptions
                var zeroBalanceGiftCards = await db.GiftCards
                    .Where(gc => gc.PurchasedByCustomerId == customerId ||
                                 gc.IssuedToCustomerId == customerId ||
                                 (gc.IssuedToCustomerId == null &&
                                  gc.RecipientEmail != null &&
                                  normalizedHistoricalEmails.Contains(gc.RecipientEmail.ToLower())))
                    .ToListAsync(ct);
                var zeroBalanceGiftCardIds = zeroBalanceGiftCards.Select(gc => gc.Id).ToList();
                foreach (var giftCard in zeroBalanceGiftCards)
                {
                    if (giftCard.PurchasedByCustomerId == customerId)
                    {
                        giftCard.PurchasedByCustomerId = null;
                    }

                    if (giftCard.IssuedToCustomerId == customerId ||
                        (giftCard.IssuedToCustomerId == null &&
                         !string.IsNullOrWhiteSpace(giftCard.RecipientEmail) &&
                         historicalEmails.Contains(giftCard.RecipientEmail.Trim())))
                    {
                        giftCard.IssuedToCustomerId = null;
                        giftCard.RecipientEmail = null;
                        giftCard.RecipientName = null;
                        giftCard.PersonalMessage = null;
                        giftCard.ExtendedData = [];
                    }
                }

                if (zeroBalanceGiftCardIds.Count > 0)
                {
                    var giftCardTransactions = await db.GiftCardTransactions
                        .Where(t => zeroBalanceGiftCardIds.Contains(t.GiftCardId) && t.Description != null)
                        .ToListAsync(ct);
                    foreach (var txn in giftCardTransactions)
                    {
                        txn.Description = CustomerPrivacyService.RedactCustomerTokens(txn.Description, redactionEmails, originalFullName);
                    }
                }

                // Detach and scrub closed/cancelled/expired draft orders (including DraftOrderLineItems & ExtendedData)
                var linkedDraftOrders = await db.DraftOrders
                    .Include(d => d.LineItems)
                    .Where(d => d.CustomerId == customerId ||
                                (d.CustomerId == null && d.CustomerEmail != null && normalizedHistoricalEmails.Contains(d.CustomerEmail.ToLower())))
                    .ToListAsync(ct);
                var linkedDraftOrderIds = linkedDraftOrders.Select(d => d.Id).ToList();
                foreach (var draft in linkedDraftOrders)
                {
                    draft.CustomerId = null;
                    draft.CustomerEmail = null;
                    draft.PurchaseOrder = null;
                    draft.Notes = null;
                    draft.PaymentLinkToken = null;
                    draft.PaymentLinkUrl = null;
                    draft.PaymentLinkLandingUrl = null;
                    draft.PaymentLinkExpiresAtUtc = null;
                    draft.ExtendedData = [];
                    draft.BillingAddress.Name = "Anonymized";
                    draft.BillingAddress.Company = null;
                    draft.BillingAddress.AddressOne = null;
                    draft.BillingAddress.AddressTwo = null;
                    draft.BillingAddress.TownCity = null;
                    draft.BillingAddress.PostalCode = null;
                    draft.BillingAddress.Email = null;
                    draft.BillingAddress.Phone = null;
                    draft.ShippingAddress.Name = "Anonymized";
                    draft.ShippingAddress.Company = null;
                    draft.ShippingAddress.AddressOne = null;
                    draft.ShippingAddress.AddressTwo = null;
                    draft.ShippingAddress.TownCity = null;
                    draft.ShippingAddress.PostalCode = null;
                    draft.ShippingAddress.Email = null;
                    draft.ShippingAddress.Phone = null;

                    foreach (var draftLine in draft.LineItems ?? [])
                    {
                        draftLine.ExtendedData = [];
                    }
                }

                // Clean up outbound deliveries associated with this customer, related entities, or exact emails (including CC/BCC/ReplyTo)
                var deliveryIdsToRemove = await CustomerPrivacyService.GetMatchingOutboundDeliveryIdsAsync(
                    db,
                    customerId,
                    invoiceIds: [],
                    orderIds: [],
                    shipmentIds: [],
                    paymentIds: [],
                    abandonedCheckoutIds: abandonedIds,
                    basketIds: basketIds,
                    normalizedEmails: normalizedHistoricalEmails,
                    emailOnly: false,
                    ct: ct,
                    draftOrderIds: linkedDraftOrderIds,
                    giftCardIds: zeroBalanceGiftCardIds,
                    subscriptionIds: null,
                    reviewInvitationIds: reviewInvitationIds,
                    returnIds: null,
                    backInStockSubscriptionIds: backInStockIds,
                    productReviewIds: productReviewIds);

                if (deliveryIdsToRemove.Count > 0)
                {
                    var deliveriesToRemove = await db.OutboundDeliveries
                        .Where(d => deliveryIdsToRemove.Contains(d.Id))
                        .ToListAsync(ct);
                    if (deliveriesToRemove.Count > 0)
                    {
                        deletedDeliveryIds = deliveriesToRemove.Select(d => d.Id).ToList();
                        db.OutboundDeliveries.RemoveRange(deliveriesToRemove);
                    }
                }

                // Scrub DataSync records, issues, sessions, runs, and collect CSV artifacts
                var dataSyncRecords = await db.DataSyncRunRecords
                    .Where(r => r.EntityKind == "Customer" && r.EntityId == customerId)
                    .ToListAsync(ct);
                var matchedDataSyncRunIds = dataSyncRecords.Select(r => r.RunId).ToHashSet();
                if (dataSyncRecords.Count > 0)
                {
                    db.DataSyncRunRecords.RemoveRange(dataSyncRecords);
                }

                var matchedDataSyncIssueIds = new HashSet<Guid>();
                foreach (var emailVariant in emailSearchVariants)
                {
                    var issueIds = await db.DataSyncIssues.AsNoTracking()
                        .Where(i =>
                            (i.EntityKey != null && i.EntityKey.ToLower().Contains(emailVariant)) ||
                            (i.RawValue != null && i.RawValue.ToLower().Contains(emailVariant)) ||
                            (i.SuggestedValue != null && i.SuggestedValue.ToLower().Contains(emailVariant)) ||
                            (i.Message != null && i.Message.ToLower().Contains(emailVariant)))
                        .Select(i => i.Id)
                        .ToListAsync(ct);
                    foreach (var id in issueIds)
                    {
                        matchedDataSyncIssueIds.Add(id);
                    }
                }
                if (matchedDataSyncIssueIds.Count > 0)
                {
                    var dataSyncIssues = await db.DataSyncIssues
                        .Where(i => matchedDataSyncIssueIds.Contains(i.Id))
                        .ToListAsync(ct);
                    foreach (var issue in dataSyncIssues)
                    {
                        matchedDataSyncRunIds.Add(issue.RunId);
                        issue.EntityKey = CustomerPrivacyService.RedactCustomerTokens(issue.EntityKey, redactionEmails, originalFullName);
                        issue.RawValue = null;
                        issue.SuggestedValue = null;
                        issue.Message = CustomerPrivacyService.RedactCustomerTokens(issue.Message, redactionEmails, originalFullName) ?? issue.Message;
                    }
                }

                var matchedDataSyncSessionIds = new HashSet<Guid>();
                foreach (var emailVariant in emailSearchVariants)
                {
                    var sessionIds = await db.DataSyncSessions.AsNoTracking()
                        .Where(s =>
                            (s.DryRunPreviewJson != null && s.DryRunPreviewJson.ToLower().Contains(emailVariant)) ||
                            (s.CellOverridesJson != null && s.CellOverridesJson.ToLower().Contains(emailVariant)) ||
                            (s.LastValidationJson != null && s.LastValidationJson.ToLower().Contains(emailVariant)))
                        .Select(s => s.Id)
                        .ToListAsync(ct);
                    foreach (var id in sessionIds)
                    {
                        matchedDataSyncSessionIds.Add(id);
                    }
                }
                if (matchedDataSyncSessionIds.Count > 0)
                {
                    var sessionsToScrub = await db.DataSyncSessions
                        .Where(s => matchedDataSyncSessionIds.Contains(s.Id))
                        .ToListAsync(ct);
                    foreach (var session in sessionsToScrub)
                    {
                        session.DryRunPreviewJson = CustomerPrivacyService.RedactCustomerTokens(session.DryRunPreviewJson, redactionEmails, originalFullName);
                        session.CellOverridesJson = CustomerPrivacyService.RedactCustomerTokens(session.CellOverridesJson, redactionEmails, originalFullName);
                        session.LastValidationJson = CustomerPrivacyService.RedactCustomerTokens(session.LastValidationJson, redactionEmails, originalFullName);
                        if (!string.IsNullOrWhiteSpace(session.ArtifactFilePath))
                        {
                            dataSyncArtifactPathsToDelete.Add(session.ArtifactFilePath);
                            session.ArtifactFilePath = null;
                        }
                        session.DateUpdatedUtc = scrubbedAtUtc;
                    }
                }

                if (matchedDataSyncRunIds.Count > 0)
                {
                    var runsToScrub = await db.DataSyncRuns
                        .Where(r => matchedDataSyncRunIds.Contains(r.Id))
                        .ToListAsync(ct);
                    foreach (var run in runsToScrub)
                    {
                        if (!string.IsNullOrWhiteSpace(run.InputFilePath))
                        {
                            dataSyncArtifactPathsToDelete.Add(run.InputFilePath);
                            run.InputFilePath = null;
                        }
                        if (!string.IsNullOrWhiteSpace(run.OutputFilePath))
                        {
                            dataSyncArtifactPathsToDelete.Add(run.OutputFilePath);
                            run.OutputFilePath = null;
                        }
                        if (!string.IsNullOrWhiteSpace(run.ErrorReportFilePath))
                        {
                            dataSyncArtifactPathsToDelete.Add(run.ErrorReportFilePath);
                            run.ErrorReportFilePath = null;
                        }
                    }
                }

                // Cancel and scrub MCP action proposals referencing this customer's ID or email
                var matchedProposalIds = new HashSet<Guid>();
                var cidDashed = customerId.ToString("D").ToLowerInvariant();
                var cidPlain = customerId.ToString("N").ToLowerInvariant();
                var idProposalIds = await db.McpActionProposals.AsNoTracking()
                    .Where(p =>
                        (p.TargetIdsJson != null && (p.TargetIdsJson.ToLower().Contains(cidDashed) || p.TargetIdsJson.ToLower().Contains(cidPlain))) ||
                        (p.PayloadJson != null && (p.PayloadJson.ToLower().Contains(cidDashed) || p.PayloadJson.ToLower().Contains(cidPlain))) ||
                        (p.PreviewJson != null && (p.PreviewJson.ToLower().Contains(cidDashed) || p.PreviewJson.ToLower().Contains(cidPlain))) ||
                        (p.ResultJson != null && (p.ResultJson.ToLower().Contains(cidDashed) || p.ResultJson.ToLower().Contains(cidPlain))))
                    .Select(p => p.Id)
                    .ToListAsync(ct);
                foreach (var id in idProposalIds)
                {
                    matchedProposalIds.Add(id);
                }
                foreach (var emailVariant in emailSearchVariants)
                {
                    var emailProposalIds = await db.McpActionProposals.AsNoTracking()
                        .Where(p =>
                            (p.Title != null && p.Title.ToLower().Contains(emailVariant)) ||
                            (p.Summary != null && p.Summary.ToLower().Contains(emailVariant)) ||
                            (p.PayloadJson != null && p.PayloadJson.ToLower().Contains(emailVariant)) ||
                            (p.PreviewJson != null && p.PreviewJson.ToLower().Contains(emailVariant)) ||
                            (p.ResultJson != null && p.ResultJson.ToLower().Contains(emailVariant)) ||
                            (p.TargetIdsJson != null && p.TargetIdsJson.ToLower().Contains(emailVariant)) ||
                            (p.ConfirmationPhrase != null && p.ConfirmationPhrase.ToLower().Contains(emailVariant)))
                        .Select(p => p.Id)
                        .ToListAsync(ct);
                    foreach (var id in emailProposalIds)
                    {
                        matchedProposalIds.Add(id);
                    }
                }
                if (matchedProposalIds.Count > 0)
                {
                    var proposalsToScrub = await db.McpActionProposals
                        .Where(p => matchedProposalIds.Contains(p.Id))
                        .ToListAsync(ct);
                    foreach (var proposal in proposalsToScrub)
                    {
                        proposal.Title = CustomerPrivacyService.RedactCustomerTokens(proposal.Title, redactionEmails, originalFullName) ?? string.Empty;
                        proposal.Summary = CustomerPrivacyService.RedactCustomerTokens(proposal.Summary, redactionEmails, originalFullName) ?? string.Empty;
                        if (proposal.Status is McpProposalStatus.Pending or McpProposalStatus.Executing)
                        {
                            proposal.Status = McpProposalStatus.Cancelled;
                            proposal.ErrorCode = "customer_deleted";
                            proposal.DateUpdatedUtc = scrubbedAtUtc;
                        }
                        proposal.PayloadJson = null;
                        proposal.PreviewJson = null;
                        proposal.ResultJson = null;
                        proposal.ConfirmationPhrase = CustomerPrivacyService.RedactCustomerTokens(proposal.ConfirmationPhrase, redactionEmails, originalFullName);
                    }
                }

                await CustomerEligibilityRuleHelper.RemoveCustomerFromEligibilityRulesAsync(db, customerId, ct);

                var remainingMethods = await db.SavedPaymentMethods
                    .Where(m => m.CustomerId == customerId)
                    .ToListAsync(ct);
                if (remainingMethods.Count > 0)
                {
                    db.SavedPaymentMethods.RemoveRange(remainingMethods);
                }

                var addresses = await db.CustomerAddresses
                    .Where(a => a.CustomerId == customerId)
                    .ToListAsync(ct);
                if (addresses.Count > 0)
                {
                    db.CustomerAddresses.RemoveRange(addresses);
                }

                db.Customers.Remove(toDelete);
                await db.SaveChangesAsync(ct);
                return true;
            });

            scope.Complete();
        }
        catch (DbUpdateException ex) when (IsForeignKeyViolation(ex))
        {
            logger.LogWarning(ex, "Cannot delete customer {CustomerId} due to foreign key constraint", customerId);
            result.AddErrorMessage("Cannot delete customer because they have existing invoices or related records. Use GDPR Erasure / Anonymization instead.");
            return result;
        }

        if (deleted)
        {
            if (customLineItemFileService != null && customUploadTokensToDelete.Count > 0)
            {
                foreach (var token in customUploadTokensToDelete)
                {
                    try
                    {
                        await customLineItemFileService.DeleteUploadAsync(token, ct);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to delete custom upload {Token} while deleting customer {CustomerId}", token, customerId);
                    }
                }
            }

            if (reviewPhotoService != null && reviewPhotoTokensToDelete.Count > 0)
            {
                foreach (var token in reviewPhotoTokensToDelete)
                {
                    try
                    {
                        reviewPhotoService.DeletePhoto(token);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to delete review photo {Token} while deleting customer {CustomerId}", token, customerId);
                    }
                }
            }

            // Clean up any temp disk attachments for deleted outbound email deliveries outside DB transaction
            if (deletedDeliveryIds.Count > 0)
            {
                var attachmentStorage = serviceProvider?.GetService<IEmailAttachmentStorageService>();
                if (attachmentStorage != null)
                {
                    foreach (var deliveryId in deletedDeliveryIds)
                    {
                        try
                        {
                            attachmentStorage.DeleteDeliveryAttachments(deliveryId);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Failed to delete email attachments for delivery {DeliveryId} during customer hard delete", deliveryId);
                        }
                    }
                }
            }

            if (dataSyncArtifactService != null && dataSyncArtifactPathsToDelete.Count > 0)
            {
                foreach (var artifactPath in dataSyncArtifactPathsToDelete)
                {
                    try
                    {
                        await dataSyncArtifactService.DeleteIfExistsAsync(artifactPath, ct);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to delete DataSync artifact {ArtifactPath} during customer hard delete", artifactPath);
                    }
                }
            }

            if (deletedCustomer.MemberKey.HasValue && memberPrivacyService != null)
            {
                try
                {
                    var memberDeleted = await memberPrivacyService.DeleteMemberAsync(deletedCustomer.MemberKey.Value, ct);
                    if (!memberDeleted)
                    {
                        logger.LogWarning(
                            "Linked Umbraco Member {MemberKey} was not deleted during customer {CustomerId} hard delete",
                            deletedCustomer.MemberKey.Value,
                            customerId);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Error deleting linked Umbraco Member {MemberKey} during customer {CustomerId} hard delete",
                        deletedCustomer.MemberKey.Value,
                        customerId);
                }
            }

            // Publish zero-PII "After" notification so downstream audit/webhook handlers never re-persist deleted PII
            var redactedDeletedCustomer = customerFactory.Create(new CreateCustomerParameters
            {
                Email = $"deleted-{deletedCustomer.Id:N}@deleted.invalid"
            });
            redactedDeletedCustomer.Id = deletedCustomer.Id;
            redactedDeletedCustomer.IsAnonymized = true;
            await notificationPublisher.PublishAsync(new CustomerDeletedNotification(redactedDeletedCustomer), ct);

            result.ResultObject = true;
            result.AddSuccessMessage("Customer deleted successfully");

            logger.LogInformation("Deleted customer {CustomerId}", customerId);
        }
        else if (result.Success)
        {
            result.AddErrorMessage("Failed to delete customer");
        }

        return result;
        }
        finally
        {
            deleteLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<List<Customer>> SearchAsync(string? searchTerm, int limit = 20, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Customers.AsNoTracking().Where(c => !c.IsAnonymized);

            query = ApplySearchFilter(query, searchTerm);

            return await query
                .OrderByDescending(c => c.DateCreated)
                .Take(limit)
                .ToListAsync(ct);
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<CustomerPageDto> GetPagedAsync(CustomerQueryParameters parameters, CancellationToken ct = default)
    {
        var page = parameters.Page;
        var pageSize = parameters.PageSize;
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 50;
        if (pageSize > 200) pageSize = 200;

        // Resolve optional Segment filter outside our EF Core scope to avoid nested scopes on SQLite
        HashSet<Guid>? segmentAllowedIds = null;
        if (parameters.SegmentId.HasValue && parameters.SegmentId.Value != Guid.Empty)
        {
            var segmentService = serviceProvider?.GetService<ICustomerSegmentService>();
            if (segmentService != null)
            {
                var ids = await segmentService.GetAllMatchingCustomerIdsAsync(parameters.SegmentId.Value, ct);
                segmentAllowedIds = ids.ToHashSet();
                if (segmentAllowedIds.Count == 0)
                {
                    return new CustomerPageDto
                    {
                        Items = [],
                        Page = page,
                        PageSize = pageSize,
                        TotalItems = 0,
                        TotalPages = 0
                    };
                }
            }
        }

        var sortBy = (parameters.SortBy ?? "dateCreated").Trim().ToLowerInvariant();
        var sortAsc = string.Equals(parameters.SortDir, "asc", StringComparison.OrdinalIgnoreCase);
        var hasTagFilter = !string.IsNullOrWhiteSpace(parameters.Tag);
        var hasCountryFilter = !string.IsNullOrWhiteSpace(parameters.CountryCode);
        var needsMetricSort = sortBy is "orders" or "totalspend" or "lastorderdate";
        var needsFullCandidatePass =
            hasTagFilter ||
            hasCountryFilter ||
            needsMetricSort ||
            (segmentAllowedIds is { Count: > SqlInClauseChunkSize }) ||
            (parameters.ExcludeIds is { Count: > SqlInClauseChunkSize });

        if (!needsFullCandidatePass)
        {
            List<Customer> pageCustomers;
            int totalItems;
            List<RawCustomerInvoiceMetricRow> invoiceRows;
            List<RawCustomerAddressLocationRow> addressRows;

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (pageCustomers, totalItems, invoiceRows, addressRows) = await scope.ExecuteWithContextAsync(async db =>
                {
                    var query = BuildFilteredCustomerQuery(db, parameters, segmentAllowedIds);

                    var total = await query.CountAsync(ct);
                    var ordered = ApplyCustomerColumnSort(query, sortBy, sortAsc);
                    var customers = await ordered
                        .Skip((page - 1) * pageSize)
                        .Take(pageSize)
                        .AsNoTracking()
                        .ToListAsync(ct);

                    var customerIds = customers.Select(c => c.Id).ToList();
                    var inv = await LoadRawInvoiceMetricRowsAsync(db, customerIds, ct);
                    var addr = await LoadRawAddressLocationRowsAsync(db, customerIds, ct);

                    return (customers, total, inv, addr);
                });
                scope.Complete();
            }

            var metricsByCustomer = await BuildCustomerMetricsMapAsync(
                pageCustomers.Select(c => c.Id).ToList(),
                invoiceRows,
                addressRows,
                ct);

            var totalPages = (int)Math.Ceiling(totalItems / (double)pageSize);
            return new CustomerPageDto
            {
                Items = pageCustomers
                    .Select(c => MapToCustomerListItemDto(c, metricsByCustomer.GetValueOrDefault(c.Id)))
                    .ToList(),
                Page = page,
                PageSize = pageSize,
                TotalItems = totalItems,
                TotalPages = totalPages
            };
        }

        // Hybrid candidate pass: SQL filters on Customer columns -> minimal projection -> exact tag/country/metric filter & sort
        List<(Guid Id, string Email, string? FirstName, string? LastName, DateTime DateCreated, string? TagsJson)> candidates;
        List<RawCustomerInvoiceMetricRow> candidateInvoiceRows = [];
        List<RawCustomerAddressLocationRow> candidateAddressRows = [];

        using (var candidateScope = efCoreScopeProvider.CreateScope())
        {
            (candidates, candidateInvoiceRows, candidateAddressRows) = await candidateScope.ExecuteWithContextAsync(async db =>
            {
                var query = BuildFilteredCustomerQuery(
                    db,
                    parameters,
                    segmentAllowedIds is { Count: <= SqlInClauseChunkSize } ? segmentAllowedIds : null,
                    applyExcludeIdsInSql: parameters.ExcludeIds is { Count: <= SqlInClauseChunkSize });

                var projected = await query
                    .Select(c => new
                    {
                        c.Id,
                        c.Email,
                        c.FirstName,
                        c.LastName,
                        c.DateCreated,
                        c.TagsJson
                    })
                    .ToListAsync(ct);

                IEnumerable<(Guid Id, string Email, string? FirstName, string? LastName, DateTime DateCreated, string? TagsJson)> filtered =
                    projected.Select(c => (c.Id, c.Email, c.FirstName, c.LastName, c.DateCreated, c.TagsJson));

                if (segmentAllowedIds is { Count: > SqlInClauseChunkSize })
                {
                    filtered = filtered.Where(c => segmentAllowedIds.Contains(c.Id));
                }

                if (parameters.ExcludeIds is { Count: > SqlInClauseChunkSize })
                {
                    var excludeSet = parameters.ExcludeIds;
                    filtered = filtered.Where(c => !excludeSet.Contains(c.Id));
                }

                if (hasTagFilter)
                {
                    var tagTarget = parameters.Tag!.Trim();
                    filtered = filtered.Where(c =>
                        ParseCustomerTags(c.TagsJson).Contains(tagTarget, StringComparer.OrdinalIgnoreCase));
                }

                var candidateList = filtered.ToList();
                if (candidateList.Count == 0)
                {
                    return (candidateList, new List<RawCustomerInvoiceMetricRow>(), new List<RawCustomerAddressLocationRow>());
                }

                var candidateIds = candidateList.Select(c => c.Id).ToList();
                var inv = (hasCountryFilter || needsMetricSort)
                    ? await LoadRawInvoiceMetricRowsAsync(db, candidateIds, ct)
                    : [];
                var addr = hasCountryFilter
                    ? await LoadRawAddressLocationRowsAsync(db, candidateIds, ct)
                    : [];

                return (candidateList, inv, addr);
            });
            candidateScope.Complete();
        }

        if (candidates.Count == 0)
        {
            return new CustomerPageDto
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = 0,
                TotalPages = 0
            };
        }

        Dictionary<Guid, CustomerListMetrics> candidateMetrics = (hasCountryFilter || needsMetricSort)
            ? await BuildCustomerMetricsMapAsync(
                candidates.Select(c => c.Id).ToList(),
                candidateInvoiceRows,
                candidateAddressRows,
                ct)
            : [];

        IEnumerable<(Guid Id, string Email, string? FirstName, string? LastName, DateTime DateCreated, string? TagsJson)> working = candidates;

        if (hasCountryFilter)
        {
            var countryTarget = parameters.CountryCode!.Trim();
            working = working.Where(c =>
                candidateMetrics.TryGetValue(c.Id, out var m) &&
                (string.Equals(m.CountryCode, countryTarget, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(m.Country, countryTarget, StringComparison.OrdinalIgnoreCase)));
        }

        var sortedCandidates = sortBy switch
        {
            "name" => sortAsc
                ? working.OrderBy(c => $"{c.FirstName} {c.LastName}".Trim(), StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Email, StringComparer.OrdinalIgnoreCase)
                : working.OrderByDescending(c => $"{c.FirstName} {c.LastName}".Trim(), StringComparer.OrdinalIgnoreCase).ThenByDescending(c => c.Email, StringComparer.OrdinalIgnoreCase),
            "email" => sortAsc
                ? working.OrderBy(c => c.Email, StringComparer.OrdinalIgnoreCase)
                : working.OrderByDescending(c => c.Email, StringComparer.OrdinalIgnoreCase),
            "orders" => sortAsc
                ? working.OrderBy(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.OrderCount : 0).ThenByDescending(c => c.DateCreated)
                : working.OrderByDescending(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.OrderCount : 0).ThenByDescending(c => c.DateCreated),
            "totalspend" => sortAsc
                ? working.OrderBy(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.TotalSpend : 0m).ThenByDescending(c => c.DateCreated)
                : working.OrderByDescending(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.TotalSpend : 0m).ThenByDescending(c => c.DateCreated),
            "lastorderdate" => sortAsc
                ? working.OrderBy(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.LastOrderDate ?? DateTime.MaxValue : DateTime.MaxValue).ThenByDescending(c => c.DateCreated)
                : working.OrderByDescending(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.LastOrderDate ?? DateTime.MinValue : DateTime.MinValue).ThenByDescending(c => c.DateCreated),
            _ => sortAsc
                ? working.OrderBy(c => c.DateCreated).ThenBy(c => c.Id)
                : working.OrderByDescending(c => c.DateCreated).ThenByDescending(c => c.Id)
        };

        var orderedList = sortedCandidates.ToList();
        var filteredTotalItems = orderedList.Count;
        var filteredTotalPages = (int)Math.Ceiling(filteredTotalItems / (double)pageSize);
        var pagedIds = orderedList
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => c.Id)
            .ToList();

        if (pagedIds.Count == 0)
        {
            return new CustomerPageDto
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = filteredTotalItems,
                TotalPages = filteredTotalPages
            };
        }

        List<Customer> hydratedCustomers;
        List<RawCustomerInvoiceMetricRow> pageInvoiceRows = [];
        List<RawCustomerAddressLocationRow> pageAddressRows = [];

        using (var hydrateScope = efCoreScopeProvider.CreateScope())
        {
            (hydratedCustomers, pageInvoiceRows, pageAddressRows) = await hydrateScope.ExecuteWithContextAsync(async db =>
            {
                var custs = await db.Customers
                    .AsNoTracking()
                    .Where(c => pagedIds.Contains(c.Id))
                    .ToListAsync(ct);

                var inv = (hasCountryFilter || needsMetricSort)
                    ? []
                    : await LoadRawInvoiceMetricRowsAsync(db, pagedIds, ct);
                var addr = hasCountryFilter
                    ? []
                    : await LoadRawAddressLocationRowsAsync(db, pagedIds, ct);

                return (custs, inv, addr);
            });
            hydrateScope.Complete();
        }

        Dictionary<Guid, CustomerListMetrics> finalMetrics;
        if (hasCountryFilter || needsMetricSort)
        {
            // Fill in saved address fallback if not already loaded during candidate pass
            if (!hasCountryFilter && pageAddressRows.Count > 0)
            {
                var addrMetrics = await BuildCustomerMetricsMapAsync(pagedIds, [], pageAddressRows, ct);
                finalMetrics = new Dictionary<Guid, CustomerListMetrics>(pagedIds.Count);
                foreach (var id in pagedIds)
                {
                    if (candidateMetrics.TryGetValue(id, out var existing))
                    {
                        if (string.IsNullOrEmpty(existing.CountryCode) && addrMetrics.TryGetValue(id, out var am))
                        {
                            finalMetrics[id] = existing with
                            {
                                CountryCode = am.CountryCode,
                                Country = existing.Country ?? am.Country,
                                TownCity = existing.TownCity ?? am.TownCity
                            };
                        }
                        else
                        {
                            finalMetrics[id] = existing;
                        }
                    }
                    else if (addrMetrics.TryGetValue(id, out var am))
                    {
                        finalMetrics[id] = am;
                    }
                }
            }
            else
            {
                finalMetrics = candidateMetrics;
            }
        }
        else
        {
            finalMetrics = await BuildCustomerMetricsMapAsync(pagedIds, pageInvoiceRows, pageAddressRows, ct);
        }

        var customerById = hydratedCustomers.ToDictionary(c => c.Id);
        var orderedDtos = pagedIds
            .Where(customerById.ContainsKey)
            .Select(id => MapToCustomerListItemDto(customerById[id], finalMetrics.GetValueOrDefault(id)))
            .ToList();

        return new CustomerPageDto
        {
            Items = orderedDtos,
            Page = page,
            PageSize = pageSize,
            TotalItems = filteredTotalItems,
            TotalPages = filteredTotalPages
        };
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetFilteredCustomerIdsAsync(
        CustomerQueryParameters parameters,
        int maxResults = 100_000,
        CancellationToken ct = default)
    {
        var cap = Math.Max(1, maxResults);

        HashSet<Guid>? segmentAllowedIds = null;
        if (parameters.SegmentId.HasValue && parameters.SegmentId.Value != Guid.Empty)
        {
            var segmentService = serviceProvider?.GetService<ICustomerSegmentService>();
            if (segmentService != null)
            {
                var ids = await segmentService.GetAllMatchingCustomerIdsAsync(parameters.SegmentId.Value, ct);
                segmentAllowedIds = ids.ToHashSet();
                if (segmentAllowedIds.Count == 0)
                {
                    return [];
                }
            }
        }

        var sortBy = (parameters.SortBy ?? "dateCreated").Trim().ToLowerInvariant();
        var sortAsc = string.Equals(parameters.SortDir, "asc", StringComparison.OrdinalIgnoreCase);
        var hasTagFilter = !string.IsNullOrWhiteSpace(parameters.Tag);
        var hasCountryFilter = !string.IsNullOrWhiteSpace(parameters.CountryCode);
        var needsMetricSort = sortBy is "orders" or "totalspend" or "lastorderdate";
        var needsFullCandidatePass =
            hasTagFilter ||
            hasCountryFilter ||
            needsMetricSort ||
            (segmentAllowedIds is { Count: > SqlInClauseChunkSize }) ||
            (parameters.ExcludeIds is { Count: > SqlInClauseChunkSize });

        if (!needsFullCandidatePass)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var sqlIds = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = BuildFilteredCustomerQuery(db, parameters, segmentAllowedIds);
                var ordered = ApplyCustomerColumnSort(query, sortBy, sortAsc);
                return await ordered
                    .Take(cap)
                    .Select(c => c.Id)
                    .ToListAsync(ct);
            });
            scope.Complete();
            return sqlIds;
        }

        List<(Guid Id, string Email, string? FirstName, string? LastName, DateTime DateCreated, string? TagsJson)> candidates;
        List<RawCustomerInvoiceMetricRow> candidateInvoiceRows = [];
        List<RawCustomerAddressLocationRow> candidateAddressRows = [];

        using (var candidateScope = efCoreScopeProvider.CreateScope())
        {
            (candidates, candidateInvoiceRows, candidateAddressRows) = await candidateScope.ExecuteWithContextAsync(async db =>
            {
                var query = BuildFilteredCustomerQuery(
                    db,
                    parameters,
                    segmentAllowedIds is { Count: <= SqlInClauseChunkSize } ? segmentAllowedIds : null,
                    applyExcludeIdsInSql: parameters.ExcludeIds is { Count: <= SqlInClauseChunkSize });

                var projected = await query
                    .Select(c => new
                    {
                        c.Id,
                        c.Email,
                        c.FirstName,
                        c.LastName,
                        c.DateCreated,
                        c.TagsJson
                    })
                    .ToListAsync(ct);

                IEnumerable<(Guid Id, string Email, string? FirstName, string? LastName, DateTime DateCreated, string? TagsJson)> filtered =
                    projected.Select(c => (c.Id, c.Email, c.FirstName, c.LastName, c.DateCreated, c.TagsJson));

                if (segmentAllowedIds is { Count: > SqlInClauseChunkSize })
                {
                    filtered = filtered.Where(c => segmentAllowedIds.Contains(c.Id));
                }

                if (parameters.ExcludeIds is { Count: > SqlInClauseChunkSize })
                {
                    var excludeSet = parameters.ExcludeIds;
                    filtered = filtered.Where(c => !excludeSet.Contains(c.Id));
                }

                if (hasTagFilter)
                {
                    var tagTarget = parameters.Tag!.Trim();
                    filtered = filtered.Where(c =>
                        ParseCustomerTags(c.TagsJson).Contains(tagTarget, StringComparer.OrdinalIgnoreCase));
                }

                var candidateList = filtered.ToList();
                if (candidateList.Count == 0)
                {
                    return (candidateList, new List<RawCustomerInvoiceMetricRow>(), new List<RawCustomerAddressLocationRow>());
                }

                var candidateIds = candidateList.Select(c => c.Id).ToList();
                var inv = (hasCountryFilter || needsMetricSort)
                    ? await LoadRawInvoiceMetricRowsAsync(db, candidateIds, ct)
                    : [];
                var addr = hasCountryFilter
                    ? await LoadRawAddressLocationRowsAsync(db, candidateIds, ct)
                    : [];

                return (candidateList, inv, addr);
            });
            candidateScope.Complete();
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        Dictionary<Guid, CustomerListMetrics> candidateMetrics = (hasCountryFilter || needsMetricSort)
            ? await BuildCustomerMetricsMapAsync(
                candidates.Select(c => c.Id).ToList(),
                candidateInvoiceRows,
                candidateAddressRows,
                ct)
            : [];

        IEnumerable<(Guid Id, string Email, string? FirstName, string? LastName, DateTime DateCreated, string? TagsJson)> working = candidates;

        if (hasCountryFilter)
        {
            var countryTarget = parameters.CountryCode!.Trim();
            working = working.Where(c =>
                candidateMetrics.TryGetValue(c.Id, out var m) &&
                (string.Equals(m.CountryCode, countryTarget, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(m.Country, countryTarget, StringComparison.OrdinalIgnoreCase)));
        }

        var sortedCandidates = sortBy switch
        {
            "name" => sortAsc
                ? working.OrderBy(c => $"{c.FirstName} {c.LastName}".Trim(), StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Email, StringComparer.OrdinalIgnoreCase)
                : working.OrderByDescending(c => $"{c.FirstName} {c.LastName}".Trim(), StringComparer.OrdinalIgnoreCase).ThenByDescending(c => c.Email, StringComparer.OrdinalIgnoreCase),
            "email" => sortAsc
                ? working.OrderBy(c => c.Email, StringComparer.OrdinalIgnoreCase)
                : working.OrderByDescending(c => c.Email, StringComparer.OrdinalIgnoreCase),
            "orders" => sortAsc
                ? working.OrderBy(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.OrderCount : 0).ThenByDescending(c => c.DateCreated)
                : working.OrderByDescending(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.OrderCount : 0).ThenByDescending(c => c.DateCreated),
            "totalspend" => sortAsc
                ? working.OrderBy(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.TotalSpend : 0m).ThenByDescending(c => c.DateCreated)
                : working.OrderByDescending(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.TotalSpend : 0m).ThenByDescending(c => c.DateCreated),
            "lastorderdate" => sortAsc
                ? working.OrderBy(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.LastOrderDate ?? DateTime.MaxValue : DateTime.MaxValue).ThenByDescending(c => c.DateCreated)
                : working.OrderByDescending(c => candidateMetrics.TryGetValue(c.Id, out var m) ? m.LastOrderDate ?? DateTime.MinValue : DateTime.MinValue).ThenByDescending(c => c.DateCreated),
            _ => sortAsc
                ? working.OrderBy(c => c.DateCreated).ThenBy(c => c.Id)
                : working.OrderByDescending(c => c.DateCreated).ThenByDescending(c => c.Id)
        };

        return sortedCandidates
            .Take(cap)
            .Select(c => c.Id)
            .ToList();
    }

    private IQueryable<Customer> BuildFilteredCustomerQuery(
        MerchelloDbContext db,
        CustomerQueryParameters parameters,
        HashSet<Guid>? segmentAllowedIds,
        bool applyExcludeIdsInSql = true)
    {
        var query = db.Customers.AsNoTracking();
        if (!parameters.IncludeAnonymized)
        {
            query = query.Where(c => !c.IsAnonymized);
        }

        query = ApplySearchFilter(query, parameters.Search);

        if (!string.IsNullOrWhiteSpace(parameters.MarketingStatus))
        {
            query = parameters.MarketingStatus.Trim().ToLowerInvariant() switch
            {
                "confirmed" => query.Where(c => c.AcceptsMarketing && c.MarketingOptInLevel == MarketingOptInLevel.ConfirmedOptIn),
                "single" => query.Where(c => c.AcceptsMarketing && c.MarketingOptInLevel != MarketingOptInLevel.ConfirmedOptIn),
                "pending" => query.Where(c => !c.AcceptsMarketing && c.MarketingOptInLevel == MarketingOptInLevel.PendingConfirmation),
                "unsubscribed" => query.Where(c => !c.AcceptsMarketing && c.MarketingOptInLevel != MarketingOptInLevel.PendingConfirmation),
                "subscribed" => query.Where(c => c.AcceptsMarketing),
                _ => query
            };
        }

        if (parameters.IsFlagged.HasValue)
        {
            var isFlagged = parameters.IsFlagged.Value;
            query = query.Where(c => c.IsFlagged == isFlagged);
        }

        if (parameters.TaxExempt.HasValue)
        {
            var taxExempt = parameters.TaxExempt.Value;
            query = query.Where(c => c.TaxExempt == taxExempt);
        }

        if (parameters.HasAccountTerms.HasValue)
        {
            var hasAccountTerms = parameters.HasAccountTerms.Value;
            query = query.Where(c => c.HasAccountTerms == hasAccountTerms);
        }

        if (parameters.HasMemberAccount.HasValue)
        {
            var hasMemberAccount = parameters.HasMemberAccount.Value;
            query = hasMemberAccount
                ? query.Where(c => c.MemberKey != null)
                : query.Where(c => c.MemberKey == null);
        }

        if (!string.IsNullOrWhiteSpace(parameters.Tag))
        {
            var rawTag = parameters.Tag.Trim();
            query = query.Where(c => c.TagsJson != null && c.TagsJson != "" && c.TagsJson != "[]");
            if (!rawTag.Any(ch => ch < 32 || ch > 127 || ch is '"' or '\'' or '\\' or '<' or '>' or '&' or '+'))
            {
                var lowered = rawTag.ToLowerInvariant();
                query = query.Where(c => c.TagsJson!.ToLower().Contains(lowered));
            }
        }

        if (segmentAllowedIds is { Count: > 0 and <= SqlInClauseChunkSize })
        {
            var allowedList = segmentAllowedIds.ToList();
            query = query.Where(c => allowedList.Contains(c.Id));
        }

        if (applyExcludeIdsInSql && parameters.ExcludeIds is { Count: > 0 and <= SqlInClauseChunkSize })
        {
            var excludeIds = parameters.ExcludeIds;
            query = query.Where(c => !excludeIds.Contains(c.Id));
        }

        return query;
    }

    private static IOrderedQueryable<Customer> ApplyCustomerColumnSort(
        IQueryable<Customer> query,
        string sortBy,
        bool sortAsc)
    {
        return sortBy switch
        {
            "name" => sortAsc
                ? query.OrderBy(c => c.FirstName ?? "").ThenBy(c => c.LastName ?? "").ThenBy(c => c.Email)
                : query.OrderByDescending(c => c.FirstName ?? "").ThenByDescending(c => c.LastName ?? "").ThenByDescending(c => c.Email),
            "email" => sortAsc
                ? query.OrderBy(c => c.Email)
                : query.OrderByDescending(c => c.Email),
            _ => sortAsc
                ? query.OrderBy(c => c.DateCreated).ThenBy(c => c.Id)
                : query.OrderByDescending(c => c.DateCreated).ThenByDescending(c => c.Id)
        };
    }

    private async Task<List<RawCustomerInvoiceMetricRow>> LoadRawInvoiceMetricRowsAsync(
        MerchelloDbContext db,
        List<Guid> customerIds,
        CancellationToken ct)
    {
        if (customerIds.Count == 0)
        {
            return [];
        }

        List<RawCustomerInvoiceMetricRow> rows = [];
        foreach (var chunk in customerIds.Distinct().Chunk(SqlInClauseChunkSize))
        {
            var chunkIds = chunk.ToList();
            var rawInvoices = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => chunkIds.Contains(i.CustomerId) && !i.IsDeleted && !i.IsCancelled)
                .Select(i => new
                {
                    i.Id,
                    i.CustomerId,
                    i.Total,
                    i.TotalInStoreCurrency,
                    i.DateCreated,
                    i.StoreCurrencyCode,
                    i.CurrencyCode,
                    BillingCountryCode = i.BillingAddress.CountryCode,
                    BillingCountry = i.BillingAddress.Country,
                    BillingTownCity = i.BillingAddress.TownCity,
                    ShippingCountryCode = i.ShippingAddress.CountryCode,
                    ShippingCountry = i.ShippingAddress.Country,
                    ShippingTownCity = i.ShippingAddress.TownCity
                })
                .ToListAsync(ct);

            if (rawInvoices.Count == 0)
            {
                continue;
            }

            var refundsByInvoice = await CustomerSpendMathHelper.LoadRefundsByInvoiceIdAsync(
                db,
                rawInvoices.Select(i => i.Id).ToList(),
                ct);

            foreach (var inv in rawInvoices)
            {
                refundsByInvoice.TryGetValue(inv.Id, out var refunds);
                var netAmount = CustomerSpendMathHelper.ComputeNetInvoiceSpend(
                    inv.Total,
                    inv.TotalInStoreCurrency,
                    inv.StoreCurrencyCode,
                    inv.CurrencyCode,
                    refunds);
                var spendCurrency = CustomerSpendMathHelper.ResolveInvoiceSpendCurrency(
                    inv.TotalInStoreCurrency.HasValue,
                    inv.StoreCurrencyCode,
                    inv.CurrencyCode);

                rows.Add(new RawCustomerInvoiceMetricRow(
                    inv.CustomerId,
                    netAmount,
                    inv.DateCreated,
                    spendCurrency,
                    inv.BillingCountryCode,
                    inv.BillingCountry,
                    inv.BillingTownCity,
                    inv.ShippingCountryCode,
                    inv.ShippingCountry,
                    inv.ShippingTownCity));
            }
        }

        return rows;
    }

    private static async Task<List<RawCustomerAddressLocationRow>> LoadRawAddressLocationRowsAsync(
        MerchelloDbContext db,
        List<Guid> customerIds,
        CancellationToken ct)
    {
        if (customerIds.Count == 0)
        {
            return [];
        }

        List<RawCustomerAddressLocationRow> rows = [];
        foreach (var chunk in customerIds.Distinct().Chunk(SqlInClauseChunkSize))
        {
            var chunkIds = chunk.ToList();
            var batch = await db.CustomerAddresses
                .AsNoTracking()
                .Where(a => chunkIds.Contains(a.CustomerId))
                .Select(a => new RawCustomerAddressLocationRow(
                    a.CustomerId,
                    a.IsDefault,
                    a.DateUpdated,
                    a.CountryCode,
                    a.Country,
                    a.TownCity))
                .ToListAsync(ct);

            rows.AddRange(batch);
        }

        return rows;
    }

    private async Task<Dictionary<Guid, CustomerListMetrics>> BuildCustomerMetricsMapAsync(
        List<Guid> customerIds,
        List<RawCustomerInvoiceMetricRow> invoiceRows,
        List<RawCustomerAddressLocationRow> addressRows,
        CancellationToken ct)
    {
        string? storeCurrencyCode = null;
        var effectiveStoreSettings = storeSettingsService ?? serviceProvider?.GetService<IMerchelloStoreSettingsService>();
        if (effectiveStoreSettings != null)
        {
            try
            {
                var runtime = await effectiveStoreSettings.GetRuntimeSettingsAsync(ct);
                if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
                {
                    storeCurrencyCode = runtime.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant();
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to resolve runtime store currency code for customer metrics.");
            }
        }

        storeCurrencyCode ??= merchelloSettings?.Value.StoreCurrencyCode?.Trim().ToUpperInvariant();

        var distinctCurrencies = invoiceRows
            .Select(r => r.SpendCurrency)
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var targetCurrency = storeCurrencyCode ?? distinctCurrencies.FirstOrDefault();
        var currencyService = serviceProvider?.GetService<ICurrencyService>();
        var decimalPlaces = !string.IsNullOrEmpty(targetCurrency) && currencyService != null
            ? currencyService.GetDecimalPlaces(targetCurrency)
            : 2;

        var isConcreteStoreScope = storeContext != null && !storeContext.IsAllStoresScope;
        var needsConversion = !string.IsNullOrEmpty(targetCurrency) &&
            (distinctCurrencies.Count > 1 ||
             (!isConcreteStoreScope && distinctCurrencies.Any(c => !string.Equals(c, targetCurrency, StringComparison.OrdinalIgnoreCase))));

        Dictionary<string, decimal?> conversionRates = new(StringComparer.OrdinalIgnoreCase);
        var hasExchangeRateCache = false;
        if (needsConversion)
        {
            var exchangeRateCache = serviceProvider?.GetService<IExchangeRateCache>();
            if (exchangeRateCache != null)
            {
                hasExchangeRateCache = true;
                foreach (var currency in distinctCurrencies)
                {
                    if (string.Equals(currency, targetCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        conversionRates[currency] = 1m;
                        continue;
                    }

                    var rate = await exchangeRateCache.GetRateAsync(currency, targetCurrency!, ct);
                    conversionRates[currency] = rate is > 0m ? rate.Value : null;
                }
            }
        }

        var invoicesByCustomer = invoiceRows
            .GroupBy(r => r.CustomerId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var bestAddressByCustomer = addressRows
            .GroupBy(a => a.CustomerId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(a => a.IsDefault).ThenByDescending(a => a.DateUpdated).First());

        var result = new Dictionary<Guid, CustomerListMetrics>(customerIds.Count);
        foreach (var id in customerIds.Distinct())
        {
            invoicesByCustomer.TryGetValue(id, out var custInvoices);
            bestAddressByCustomer.TryGetValue(id, out var addr);

            var orderCount = custInvoices?.Count ?? 0;
            var convertibleOrderCount = 0;
            decimal totalSpend = 0m;
            DateTime? lastOrderDate = null;
            string? countryCode = null;
            string? country = null;
            string? townCity = null;

            if (custInvoices is { Count: > 0 })
            {
                foreach (var inv in custInvoices)
                {
                    var cur = inv.SpendCurrency;

                    if (!needsConversion ||
                        !hasExchangeRateCache ||
                        string.IsNullOrEmpty(cur) ||
                        string.Equals(cur, targetCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        totalSpend += inv.NetAmount;
                        convertibleOrderCount++;
                    }
                    else if (conversionRates.TryGetValue(cur, out var rate) && rate.HasValue)
                    {
                        totalSpend += inv.NetAmount * rate.Value;
                        convertibleOrderCount++;
                    }
                }

                var latest = custInvoices.OrderByDescending(i => i.DateCreated).First();
                lastOrderDate = latest.DateCreated;
                countryCode = !string.IsNullOrWhiteSpace(latest.BillingCountryCode)
                    ? latest.BillingCountryCode.Trim().ToUpperInvariant()
                    : (!string.IsNullOrWhiteSpace(latest.ShippingCountryCode) ? latest.ShippingCountryCode.Trim().ToUpperInvariant() : null);
                country = !string.IsNullOrWhiteSpace(latest.BillingCountry)
                    ? latest.BillingCountry.Trim()
                    : (!string.IsNullOrWhiteSpace(latest.ShippingCountry) ? latest.ShippingCountry.Trim() : null);
                townCity = !string.IsNullOrWhiteSpace(latest.BillingTownCity)
                    ? latest.BillingTownCity.Trim()
                    : (!string.IsNullOrWhiteSpace(latest.ShippingTownCity) ? latest.ShippingTownCity.Trim() : null);
            }

            if (addr != null)
            {
                countryCode ??= !string.IsNullOrWhiteSpace(addr.CountryCode) ? addr.CountryCode.Trim().ToUpperInvariant() : null;
                country ??= !string.IsNullOrWhiteSpace(addr.Country) ? addr.Country.Trim() : null;
                townCity ??= !string.IsNullOrWhiteSpace(addr.TownCity) ? addr.TownCity.Trim() : null;
            }

            result[id] = new CustomerListMetrics(
                orderCount,
                convertibleOrderCount,
                Math.Round(totalSpend, decimalPlaces, MidpointRounding.AwayFromZero),
                decimalPlaces,
                lastOrderDate,
                countryCode,
                country,
                townCity,
                targetCurrency);
        }

        return result;
    }

    private static List<string> ParseCustomerTags(string? tagsJson)
    {
        if (string.IsNullOrWhiteSpace(tagsJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(tagsJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <inheritdoc />
    public async Task<int> GetCountAsync(CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
            await db.Customers.CountAsync(c => !c.IsAnonymized, ct));
        scope.Complete();
        return count;
    }

    /// <inheritdoc />
    public async Task<bool> AnyExistAsync(CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var exists = await scope.ExecuteWithContextAsync(async db =>
            await db.Customers.AnyAsync(ct));
        scope.Complete();
        return exists;
    }

    /// <inheritdoc />
    public async Task<List<Customer>> GetByIdsAsync(List<Guid> customerIds, CancellationToken ct = default)
    {
        if (customerIds.Count == 0)
            return [];

        var distinctIds = customerIds.Distinct().ToList();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            List<Customer> customers = [];
            foreach (var chunk in distinctIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.Customers
                    .AsNoTracking()
                    .Where(c => chunkIds.Contains(c.Id))
                    .ToListAsync(ct);
                customers.AddRange(batch);
            }

            return customers;
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<List<CustomerListItemDto>> GetDtosByIdsAsync(List<Guid> customerIds, CancellationToken ct = default)
    {
        if (customerIds.Count == 0)
            return [];

        var distinctIds = customerIds.Distinct().ToList();
        List<Customer> customers;
        List<RawCustomerInvoiceMetricRow> invoiceRows;
        List<RawCustomerAddressLocationRow> addressRows;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (customers, invoiceRows, addressRows) = await scope.ExecuteWithContextAsync(async db =>
            {
                List<Customer> loaded = [];
                foreach (var chunk in distinctIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batchCustomers = await db.Customers
                        .AsNoTracking()
                        .Where(c => chunkIds.Contains(c.Id))
                        .ToListAsync(ct);
                    loaded.AddRange(batchCustomers);
                }

                var inv = await LoadRawInvoiceMetricRowsAsync(db, distinctIds, ct);
                var addr = await LoadRawAddressLocationRowsAsync(db, distinctIds, ct);
                return (loaded, inv, addr);
            });
            scope.Complete();
        }

        var metricsByCustomer = await BuildCustomerMetricsMapAsync(distinctIds, invoiceRows, addressRows, ct);
        return customers
            .Select(c => MapToCustomerListItemDto(c, metricsByCustomer.GetValueOrDefault(c.Id)))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<List<string>> GetCustomerTagsAsync(Guid customerId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var customer = await db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == customerId, ct);
            return customer?.Tags ?? [];
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task SetCustomerTagsAsync(Guid customerId, List<string> tags, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == customerId, ct);
            if (customer == null) return false;

            var newTags = tags
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrEmpty(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            customer.SetTags(newTags);
            customer.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        logger.LogInformation("Updated tags for customer {CustomerId}", customerId);
    }

    /// <inheritdoc />
    public async Task<List<string>> GetAllUniqueTagsAsync(CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var rawTagColumns = await db.Customers
                .AsNoTracking()
                .Where(c => c.TagsJson != null && c.TagsJson != "")
                .Select(c => c.TagsJson!)
                .Distinct()
                .ToListAsync(ct);

            var uniqueTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tagsJson in rawTagColumns)
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<string>>(tagsJson);
                    if (parsed == null) continue;

                    foreach (var tag in parsed)
                    {
                        if (!string.IsNullOrWhiteSpace(tag))
                        {
                            uniqueTags.Add(tag);
                        }
                    }
                }
                catch (JsonException)
                {
                    // Skip malformed tag JSON
                }
            }

            return uniqueTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<List<CustomerLookupResultDto>> SearchCustomersAsync(
        string? email,
        string? name,
        int limit = 10,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email) && string.IsNullOrWhiteSpace(name))
        {
            return [];
        }

        if (limit < 1)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var searchEmail = email?.Trim().ToLowerInvariant();
            var searchName = name?.Trim().ToLowerInvariant();
            List<CustomerLookupResultDto> customers = [];
            var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // First, search registered Customers table for best matches
            var customerQuery = db.Customers.AsNoTracking().Where(c => !c.IsAnonymized);

            var isUnifiedSearch = !string.IsNullOrEmpty(searchEmail) &&
                                  !string.IsNullOrEmpty(searchName) &&
                                  string.Equals(searchEmail, searchName, StringComparison.Ordinal);

            if (isUnifiedSearch)
            {
                customerQuery = customerQuery.Where(c =>
                    c.Email.ToLower().Contains(searchEmail!) ||
                    (c.FirstName != null && c.FirstName.ToLower().Contains(searchName!)) ||
                    (c.LastName != null && c.LastName.ToLower().Contains(searchName!)) ||
                    (((c.FirstName ?? "") + " " + (c.LastName ?? "")).ToLower().Contains(searchName!)));
            }
            else
            {
                if (!string.IsNullOrEmpty(searchEmail))
                {
                    customerQuery = customerQuery.Where(c => c.Email.ToLower().Contains(searchEmail));
                }

                if (!string.IsNullOrEmpty(searchName))
                {
                    customerQuery = customerQuery.Where(c =>
                        (c.FirstName != null && c.FirstName.ToLower().Contains(searchName)) ||
                        (c.LastName != null && c.LastName.ToLower().Contains(searchName)) ||
                        (((c.FirstName ?? "") + " " + (c.LastName ?? "")).ToLower().Contains(searchName)));
                }
            }

            var registeredCustomers = await customerQuery
                .OrderByDescending(c => c.DateCreated)
                .Take(limit)
                .ToListAsync(ct);

            // Batch fetch invoices for all matched registered customers (avoids N+1 queries)
            var registeredIds = registeredCustomers.Select(c => c.Id).Distinct().ToList();
            var invoicesByCustomer = new Dictionary<Guid, List<Accounting.Models.Invoice>>();

            if (registeredIds.Count > 0)
            {
                foreach (var chunk in registeredIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var batchInvoices = await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Where(i => chunkIds.Contains(i.CustomerId) && !i.IsDeleted)
                        .OrderByDescending(i => i.DateCreated)
                        .ToListAsync(ct);

                    foreach (var group in batchInvoices.GroupBy(i => i.CustomerId))
                    {
                        invoicesByCustomer[group.Key] = group.Take(10).ToList();
                    }
                }
            }

            // Add registered customers first
            foreach (var customer in registeredCustomers)
            {
                if (!seenEmails.Add(customer.Email))
                    continue;

                var customerInvoices = invoicesByCustomer.GetValueOrDefault(customer.Id) ?? [];
                var mostRecentInvoice = customerInvoices.FirstOrDefault();

                var dto = new CustomerLookupResultDto
                {
                    CustomerId = customer.Id,
                    Name = $"{customer.FirstName} {customer.LastName}".Trim(),
                    Email = customer.Email,
                    Phone = customer.Phone ?? mostRecentInvoice?.BillingAddress.Phone,
                    PastShippingAddresses = customerInvoices
                        .Select(i => i.ShippingAddress)
                        .Where(a => !string.IsNullOrWhiteSpace(a.AddressOne))
                        .DistinctBy(NormalizeAddressKey)
                        .Select(MapAddressToDto)
                        .ToList(),
                    HasAccountTerms = customer.HasAccountTerms,
                    CreditLimit = customer.CreditLimit
                };

                if (mostRecentInvoice != null)
                {
                    dto.BillingAddress = MapAddressToDto(mostRecentInvoice.BillingAddress);
                }
                else
                {
                    dto.BillingAddress = new AddressDto
                    {
                        Name = string.IsNullOrWhiteSpace(dto.Name) ? null : dto.Name,
                        Email = customer.Email
                    };
                }

                customers.Add(dto);
            }

            // If we haven't reached the limit, search invoices for guest customers
            if (customers.Count < limit)
            {
                // Query invoices matching the search criteria
                var query = db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted);

                // Apply search filters for invoice-based search
                if (isUnifiedSearch)
                {
                    query = query.Where(i =>
                        (i.BillingAddress.Email != null && i.BillingAddress.Email.ToLower().Contains(searchEmail!)) ||
                        (i.BillingAddress.Name != null && i.BillingAddress.Name.ToLower().Contains(searchName!)));
                }
                else
                {
                    if (!string.IsNullOrEmpty(searchEmail))
                    {
                        query = query.Where(i => i.BillingAddress.Email != null &&
                            i.BillingAddress.Email.ToLower().Contains(searchEmail));
                    }

                    if (!string.IsNullOrEmpty(searchName))
                    {
                        query = query.Where(i => i.BillingAddress.Name != null &&
                            i.BillingAddress.Name.ToLower().Contains(searchName));
                    }
                }

                // Get matching invoices, ordered by most recent
                // Load full entities to ensure owned entities (Address, CountyState) are properly included
                var invoices = await query
                    .OrderByDescending(i => i.DateCreated)
                    .Take(100) // Limit to prevent scanning too many records
                    .ToListAsync(ct);

                // Group by billing email to get unique customers (skip already-found registered customers and anonymized placeholders)
                var remainingLimit = limit - customers.Count;
                var customerGroups = invoices
                    .Where(i => !string.IsNullOrWhiteSpace(i.BillingAddress.Email) &&
                                !i.BillingAddress.Email!.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase) &&
                                !seenEmails.Contains(i.BillingAddress.Email!))
                    .GroupBy(i => i.BillingAddress.Email!.ToLowerInvariant())
                    .Take(remainingLimit);

                foreach (var group in customerGroups)
                {
                    var firstInvoice = group.First();
                    var billingAddress = firstInvoice.BillingAddress;

                    if (!seenEmails.Add(billingAddress.Email!))
                        continue;

                    // Collect unique shipping addresses from all invoices for this customer
                    var shippingAddresses = group
                        .Select(i => i.ShippingAddress)
                        .Where(a => !string.IsNullOrWhiteSpace(a.AddressOne))
                        .DistinctBy(NormalizeAddressKey)
                        .Select(MapAddressToDto)
                        .ToList();

                    customers.Add(new CustomerLookupResultDto
                    {
                        Name = billingAddress.Name ?? string.Empty,
                        Email = billingAddress.Email ?? string.Empty,
                        Phone = billingAddress.Phone,
                        BillingAddress = MapAddressToDto(billingAddress),
                        PastShippingAddresses = shippingAddresses
                    });
                }
            }

            return customers;
        });

        scope.Complete();
        return result;
    }

    private static string NormalizeAddressKey(Address address)
    {
        var key = $"{address.AddressOne?.Trim().ToLowerInvariant()}|{address.TownCity?.Trim().ToLowerInvariant()}|{address.PostalCode?.Trim().ToLowerInvariant()}|{address.CountryCode?.Trim().ToLowerInvariant()}";
        return key;
    }

    private static IQueryable<Customer> ApplySearchFilter(IQueryable<Customer> query, string? searchTerm)
    {
        if (string.IsNullOrWhiteSpace(searchTerm)) return query;

        var term = searchTerm.Trim().ToLowerInvariant();
        return query.Where(c =>
            c.Email.ToLower().Contains(term) ||
            (c.FirstName != null && c.FirstName.ToLower().Contains(term)) ||
            (c.LastName != null && c.LastName.ToLower().Contains(term)) ||
            (((c.FirstName ?? "") + " " + (c.LastName ?? "")).ToLower().Contains(term)));
    }

    private static CustomerListItemDto MapToCustomerListItemDto(Customer customer, CustomerListMetrics? metrics)
    {
        var orderCount = metrics?.OrderCount ?? 0;
        var aovDenominator = metrics?.ConvertibleOrderCount ?? orderCount;
        var totalSpend = metrics?.TotalSpend ?? 0m;
        var decimalPlaces = metrics?.CurrencyDecimalPlaces ?? 2;
        var aov = aovDenominator > 0 ? Math.Round(totalSpend / aovDenominator, decimalPlaces, MidpointRounding.AwayFromZero) : 0m;

        return new CustomerListItemDto
        {
            Id = customer.Id,
            Email = customer.Email,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Phone = customer.Phone,
            Notes = customer.Notes,
            TaxExempt = customer.TaxExempt,
            TaxExemptionNumber = customer.TaxExemptionNumber,
            PreferredCulture = customer.PreferredCulture,
            MemberKey = customer.MemberKey,
            DateCreated = customer.DateCreated,
            OrderCount = orderCount,
            TotalSpend = totalSpend,
            AverageOrderValue = aov,
            CurrencyCode = metrics?.CurrencyCode,
            LastOrderDate = metrics?.LastOrderDate,
            CountryCode = metrics?.CountryCode,
            Country = metrics?.Country,
            TownCity = metrics?.TownCity,
            Tags = customer.Tags,
            IsFlagged = customer.IsFlagged,
            AcceptsMarketing = customer.AcceptsMarketing,
            AcceptsMarketingUpdatedAtUtc = customer.AcceptsMarketingUpdatedAtUtc,
            MarketingConsentSource = customer.MarketingConsentSource,
            MarketingOptInLevel = customer.MarketingOptInLevel,
            HasAccountTerms = customer.HasAccountTerms,
            PaymentTermsDays = customer.PaymentTermsDays,
            CreditLimit = customer.CreditLimit,
            IsAnonymized = customer.IsAnonymized,
            DateAnonymizedUtc = customer.DateAnonymizedUtc,
            AccountActivationInviteSentAtUtc = TryReadExtendedDateTimeUtc(
                customer.ExtendedData,
                Constants.ExtendedDataKeys.CustomerAccountActivationInviteSentAtUtc),
            AccountActivatedAtUtc = TryReadExtendedDateTimeUtc(
                customer.ExtendedData,
                Constants.ExtendedDataKeys.CustomerAccountActivationActivatedAtUtc)
        };
    }

    private static DateTime? TryReadExtendedDateTimeUtc(Dictionary<string, object>? extendedData, string key)
    {
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw))
        {
            return null;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is DateTime dt)
        {
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        if (unwrapped is string str &&
            !string.IsNullOrWhiteSpace(str) &&
            DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed.UtcDateTime;
        }

        return null;
    }

    private static void CollectUploadTokens(
        string? customPropertiesJson,
        Checkout.Services.Interfaces.ICustomLineItemFileService fileService,
        HashSet<string> tokens)
    {
        if (string.IsNullOrWhiteSpace(customPropertiesJson))
        {
            return;
        }

        var dict = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(customPropertiesJson);
        foreach (var val in dict.Values)
        {
            if (fileService.IsValidToken(val))
            {
                tokens.Add(val.Trim());
            }
        }
    }

    private static async Task<List<string>> GetDeleteBlockersAsync(
        MerchelloDbContext db,
        Guid customerId,
        string? customerEmail,
        CancellationToken ct)
    {
        List<string> blockers = [];
        var normalizedEmail = (customerEmail ?? string.Empty).Trim().ToLowerInvariant();

        if (await db.Invoices.AnyAsync(i => i.CustomerId == customerId, ct))
        {
            blockers.Add("invoices");
        }

        if (await db.Subscriptions.AnyAsync(s => s.CustomerId == customerId, ct))
        {
            blockers.Add("subscriptions");
        }

        if (await db.Returns.AnyAsync(r => r.CustomerId == customerId, ct))
        {
            blockers.Add("returns");
        }

        var hasActiveGiftCardBalance = db.Database.IsSqlite()
            ? await db.GiftCards.AnyAsync(
                gc => (gc.PurchasedByCustomerId == customerId ||
                       gc.IssuedToCustomerId == customerId ||
                       (!string.IsNullOrEmpty(normalizedEmail) && gc.IssuedToCustomerId == null && gc.RecipientEmail != null && gc.RecipientEmail.ToLower() == normalizedEmail)) &&
                      (double)gc.CurrentBalance > 0d,
                ct)
            : await db.GiftCards.AnyAsync(
                gc => (gc.PurchasedByCustomerId == customerId ||
                       gc.IssuedToCustomerId == customerId ||
                       (!string.IsNullOrEmpty(normalizedEmail) && gc.IssuedToCustomerId == null && gc.RecipientEmail != null && gc.RecipientEmail.ToLower() == normalizedEmail)) &&
                      gc.CurrentBalance > 0m,
                ct);

        if (hasActiveGiftCardBalance)
        {
            blockers.Add("active gift cards with remaining balance");
        }

        if (await db.DraftOrders.AnyAsync(
                d => (d.CustomerId == customerId ||
                      (!string.IsNullOrEmpty(normalizedEmail) && d.CustomerId == null && d.CustomerEmail != null && d.CustomerEmail.ToLower() == normalizedEmail)) &&
                     (d.Status == DraftOrderStatus.Open || d.Status == DraftOrderStatus.LinkSent),
                ct))
        {
            blockers.Add("open draft orders");
        }

        return blockers;
    }

    private static bool IsMemberKeyUniqueViolation(DbUpdateException ex)
    {
        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("MemberKey", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidEmail(string email)
    {
        try
        {
            var address = new MailAddress(email);
            return string.Equals(address.Address, email, StringComparison.OrdinalIgnoreCase);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task<(bool RequireDoubleOptIn, string? WebsiteUrl)> ResolveDoubleOptInSettingsAsync(CancellationToken ct)
    {
        var effectiveStoreSettingsService = storeSettingsService ?? serviceProvider?.GetService<IMerchelloStoreSettingsService>();
        if (effectiveStoreSettingsService != null)
        {
            try
            {
                var runtime = await effectiveStoreSettingsService.GetRuntimeSettingsAsync(ct);
                return (runtime.Checkout.RequireMarketingDoubleOptIn, runtime.Merchello.Store?.WebsiteUrl);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to resolve runtime store settings for marketing double opt-in.");
            }
        }

        return (false, merchelloSettings?.Value.Store?.WebsiteUrl);
    }

    private async Task PublishMarketingConfirmationNotificationAsync(
        Customer customer,
        string? websiteUrl,
        CancellationToken ct)
    {
        var protectorProvider = dataProtectionProvider ?? serviceProvider?.GetService<IDataProtectionProvider>();
        if (protectorProvider == null)
        {
            logger.LogWarning(
                "Skipping marketing double-opt-in confirmation email for customer {CustomerId} because IDataProtectionProvider is unavailable.",
                customer.Id);
            return;
        }

        try
        {
            var expiresUtc = DateTime.UtcNow.AddDays(MarketingConfirmationExpiryDays);
            var payload = JsonSerializer.Serialize(new
            {
                customerId = customer.Id.ToString("D"),
                email = customer.Email,
                expiresUtc = expiresUtc.ToString("O", CultureInfo.InvariantCulture),
                requestedAtTicks = customer.AcceptsMarketingUpdatedAtUtc?.Ticks
            });

            var protector = protectorProvider.CreateProtector(MarketingConfirmationProtectorPurpose);
            var token = protector.Protect(payload);
            var confirmationUrl = StoreUrlHelper.BuildStorefrontUrl(
                websiteUrl,
                $"/marketing/confirm?token={Uri.EscapeDataString(token)}");

            if (string.IsNullOrWhiteSpace(websiteUrl) ||
                !Uri.TryCreate(websiteUrl.Trim(), UriKind.Absolute, out var parsedWebsiteUri) ||
                (parsedWebsiteUri.Scheme != Uri.UriSchemeHttp && parsedWebsiteUri.Scheme != Uri.UriSchemeHttps))
            {
                logger.LogWarning(
                    "Store WebsiteUrl ('{WebsiteUrl}') is blank or not an absolute HTTP(S) URL when sending marketing double-opt-in confirmation email for customer {CustomerId}. Generated confirmation links may be broken in email clients; configure Store Settings > General > Website URL.",
                    websiteUrl ?? string.Empty,
                    customer.Id);
            }

            await notificationPublisher.PublishAsync(
                new CustomerMarketingConfirmationRequestedNotification(customer, token, confirmationUrl, expiresUtc),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to publish CustomerMarketingConfirmationRequestedNotification for customer {CustomerId}.",
                customer.Id);
        }
    }

    private static DateTime ResolveNextMarketingTimestamp(DateTime? previousUtc)
    {
        var now = DateTime.UtcNow;
        if (previousUtc.HasValue && now.Ticks <= previousUtc.Value.Ticks)
        {
            return new DateTime(previousUtc.Value.Ticks + TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        }

        return now;
    }

    private void TryAddMarketingConsentAuditEntry(
        MerchelloDbContext db,
        Customer customer,
        bool previousAcceptsMarketing,
        MarketingOptInLevel previousOptInLevel,
        string? consentSource,
        string actionDescription)
    {
        var factory = auditTrailEntryFactory ?? serviceProvider?.GetService<AuditTrailEntryFactory>();
        if (factory == null)
        {
            return;
        }

        var entry = factory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "Customer",
            EntityId = customer.Id,
            EntityReference = customer.Email,
            Action = AuditAction.Updated,
            ActionDescription = actionDescription,
            Source = "MarketingConsent",
            ExtendedData = new Dictionary<string, object>
            {
                ["previousAcceptsMarketing"] = previousAcceptsMarketing,
                ["newAcceptsMarketing"] = customer.AcceptsMarketing,
                ["previousOptInLevel"] = previousOptInLevel.ToString(),
                ["newOptInLevel"] = customer.MarketingOptInLevel.ToString(),
                ["consentSource"] = consentSource ?? string.Empty
            }
        });
        db.AuditTrailEntries.Add(entry);
    }

    private static async Task PropagateOptOutToAbandonedCheckoutsAsync(
        MerchelloDbContext db,
        Guid customerId,
        string? email,
        DateTime optedOutAtUtc,
        CancellationToken ct)
    {
        var normalizedEmail = string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
        var activeCheckouts = await db.AbandonedCheckouts
            .Where(ac =>
                (ac.Status == Checkout.Models.AbandonedCheckoutStatus.Active ||
                 ac.Status == Checkout.Models.AbandonedCheckoutStatus.Abandoned) &&
                (ac.CustomerId == customerId ||
                 (normalizedEmail != null && ac.Email != null && ac.Email.ToLower() == normalizedEmail)))
            .ToListAsync(ct);

        foreach (var checkout in activeCheckouts)
        {
            checkout.AcceptsMarketing = false;
            if (!checkout.IsUnsubscribed)
            {
                checkout.IsUnsubscribed = true;
                checkout.DateUnsubscribedUtc = optedOutAtUtc;
            }
        }
    }

    private static string? NormalizeConsentSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        var trimmed = source.Trim();
        return trimmed.Length > 100 ? trimmed[..100] : trimmed;
    }

    private static string? MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var parts = email.Split('@');
        if (parts.Length != 2 || parts[0].Length == 0)
        {
            return email;
        }

        var local = parts[0];
        var visible = local.Length <= 2 ? local[..1] : local[..2];
        return $"{visible}***@{parts[1]}";
    }

    private static AddressDto MapAddressToDto(Address address)
    {
        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = string.IsNullOrWhiteSpace(address.CountyState?.Name)
                ? address.CountyState?.RegionCode
                : address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }
}
