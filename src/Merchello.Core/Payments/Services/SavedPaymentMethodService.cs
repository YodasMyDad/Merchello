using System.Collections.Concurrent;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.SavedPaymentMethodNotifications;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Service for managing saved payment methods (vaulted at payment providers).
/// </summary>
public class SavedPaymentMethodService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentProviderManager providerManager,
    ICustomerService customerService,
    SavedPaymentMethodFactory factory,
    IMerchelloNotificationPublisher notificationPublisher,
    IPaymentIdempotencyService idempotencyService,
    ILogger<SavedPaymentMethodService> logger,
    IPaymentService? paymentService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : ISavedPaymentMethodService
{
    private static readonly ConcurrentDictionary<string, (Guid CustomerId, DateTime ExpiresAtUtc)> VaultSetupBindings =
        new(StringComparer.Ordinal);

    /// <summary>
    /// <see cref="SavedPaymentMethod.ExtendedData"/> keys under which providers store an identifier that stays the
    /// same every time the same card is vaulted (Stripe <c>card.fingerprint</c>, Braintree
    /// <c>uniqueNumberIdentifier</c>), while the provider token itself is new on every vaulting.
    /// </summary>
    private static readonly string[] InstrumentIdentityKeys = ["fingerprint", "uniqueNumberIdentifier"];

    /// <summary>
    /// Earlier provider tokens of the same card that a record replaced, so deleting the record (or GDPR erasure)
    /// still revokes all of them at the provider.
    /// </summary>
    private const string SupersededProviderMethodIdsKey = Constants.ExtendedDataKeys.SavedPaymentMethodSupersededProviderMethodIds;

    private const int MaxSupersededProviderMethodIds = 25;

    private readonly PaymentAttemptLedger _attempts = new(
        efCoreScopeProvider,
        providerManager,
        logger,
        storeSettingsService,
        storeContext,
        multiStoreService);

    private static string? GetInstrumentIdentity(SavedPaymentMethod method)
    {
        foreach (var key in InstrumentIdentityKeys)
        {
            if (method.ExtendedData.TryGetValue(key, out var raw) &&
                raw.UnwrapJsonElement()?.ToString() is { } value &&
                !string.IsNullOrWhiteSpace(value))
            {
                return $"{key}:{value.Trim()}";
            }
        }

        return null;
    }

    private static List<string> GetSupersededProviderMethodIds(SavedPaymentMethod method) =>
        method.ExtendedData.TryGetValue(SupersededProviderMethodIdsKey, out var raw) &&
        raw.UnwrapJsonElement()?.ToString() is { } value
            ? value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(id => !string.Equals(id, method.ProviderMethodId, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList()
            : [];

    /// <summary>
    /// Finds the customer's existing record for the same card (same store scope, provider and method type) when the
    /// provider supplied a stable card identifier. Without one nothing is matched: brand, last four digits and expiry
    /// alone can describe two different cards.
    /// </summary>
    private static async Task<SavedPaymentMethod?> FindSameInstrumentAsync(
        MerchelloDbContext db,
        SavedPaymentMethod savedMethod,
        bool asNoTracking,
        CancellationToken cancellationToken)
    {
        var identity = GetInstrumentIdentity(savedMethod);
        if (identity == null)
        {
            return null;
        }

        var query = db.SavedPaymentMethods.Where(m =>
            m.CustomerId == savedMethod.CustomerId &&
            m.StoreId == savedMethod.StoreId &&
            m.ProviderAlias == savedMethod.ProviderAlias &&
            m.MethodType == savedMethod.MethodType);
        if (asNoTracking)
        {
            query = query.AsNoTracking();
        }

        // ExtendedData is a JSON column: a customer's handful of methods is matched in memory.
        var candidates = await query.ToListAsync(cancellationToken);
        return candidates
            .Where(m => string.Equals(GetInstrumentIdentity(m), identity, StringComparison.Ordinal))
            .OrderByDescending(m => m.IsDefault)
            .ThenByDescending(m => m.DateCreated)
            .FirstOrDefault();
    }

    /// <summary>
    /// Points an existing record at the newest provider token of the same card. The newest token is the one the
    /// shopper just authenticated, and subscription set-up looks the record up by it. Earlier tokens stay valid at
    /// the provider (provider-side subscriptions may bill them) and are remembered for revocation on delete.
    /// </summary>
    private static void ReplaceProviderMethodId(SavedPaymentMethod existing, SavedPaymentMethod replacement)
    {
        var superseded = GetSupersededProviderMethodIds(existing);
        superseded.Add(existing.ProviderMethodId);
        superseded = superseded
            .Where(id => !string.IsNullOrWhiteSpace(id) &&
                         !string.Equals(id, replacement.ProviderMethodId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .TakeLast(MaxSupersededProviderMethodIds)
            .ToList();

        var extendedData = new Dictionary<string, object>(existing.ExtendedData);
        foreach (var (key, value) in replacement.ExtendedData)
        {
            extendedData[key] = value;
        }

        extendedData[SupersededProviderMethodIdsKey] = string.Join(',', superseded);

        existing.ExtendedData = extendedData;
        existing.ProviderMethodId = replacement.ProviderMethodId;
    }

    private static string BuildVaultSetupBindingKey(string providerAlias, string setupSessionId) =>
        $"{providerAlias.Trim().ToLowerInvariant()}:{setupSessionId.Trim()}";

    private static void RecordVaultSetupBinding(string providerAlias, string? setupSessionId, Guid customerId)
    {
        if (string.IsNullOrWhiteSpace(setupSessionId) || customerId == Guid.Empty)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (VaultSetupBindings.Count > 4096)
        {
            foreach (var entry in VaultSetupBindings)
            {
                if (entry.Value.ExpiresAtUtc <= now)
                {
                    VaultSetupBindings.TryRemove(entry.Key, out _);
                }
            }
        }

        VaultSetupBindings[BuildVaultSetupBindingKey(providerAlias, setupSessionId)] =
            (customerId, now.AddMinutes(60));
    }
    // =====================================================
    // Query
    // =====================================================

    /// <inheritdoc />
    public async Task<IEnumerable<SavedPaymentMethod>> GetCustomerPaymentMethodsAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        List<SavedPaymentMethod> methods;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            methods = await scope.ExecuteWithContextAsync(async db =>
                await db.SavedPaymentMethods
                    .AsNoTracking()
                    .Where(m => m.CustomerId == customerId)
                    .OrderByDescending(m => m.IsDefault)
                    .ThenByDescending(m => m.DateCreated)
                    .ToListAsync(cancellationToken));
            scope.Complete();
        }

        return await FilterMethodsForActiveStoreAsync(methods, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<SavedPaymentMethod?> GetPaymentMethodAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.SavedPaymentMethods
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == id, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<SavedPaymentMethod?> GetDefaultPaymentMethodAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        List<SavedPaymentMethod> defaults;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            defaults = await scope.ExecuteWithContextAsync(async db =>
                await db.SavedPaymentMethods
                    .AsNoTracking()
                    .Where(m => m.CustomerId == customerId && m.IsDefault)
                    .OrderByDescending(m => m.DateUpdated)
                    .ToListAsync(cancellationToken));
            scope.Complete();
        }

        var visibleDefaults = await FilterMethodsForActiveStoreAsync(defaults, cancellationToken);
        return visibleDefaults.FirstOrDefault();
    }

    /// <summary>
    /// True when <see cref="SavedPaymentMethod.StoreId"/> is authoritative for the row, even when it is null
    /// (= vaulted under the Global provider configuration). Stamped rows follow the strict rule: they are only
    /// listed, charged and revoked under a provider setting with exactly the same store scope.
    /// </summary>
    private static bool HasStampedStoreScope(SavedPaymentMethod method) =>
        method.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.SavedPaymentMethodStoreScopeStamped, out var stamped) &&
        stamped.UnwrapJsonElement() is true;

    /// <summary>
    /// True for a row vaulted before <see cref="SavedPaymentMethod.StoreId"/> existed: a null StoreId without the
    /// stamp means the store scope is unknown (it may have been vaulted under Global or under a store override),
    /// not "Global". Such a row stays usable under the effective provider setting and is adopted into that setting's
    /// scope by <see cref="AdoptLegacyStoreScopeAsync"/> once a charge succeeds there.
    /// Residual: a legacy token vaulted under Global but first used in a store that has its own override simply
    /// fails at that store's gateway and stays unstamped (still listed there) until it is charged under Global.
    /// </summary>
    private static bool IsLegacyStoreScope(SavedPaymentMethod method) =>
        !method.StoreId.HasValue && !HasStampedStoreScope(method);

    /// <summary>
    /// Whether the card can be charged with these credentials: it was saved with them, or it is not known with which.
    /// </summary>
    internal static bool BelongsToAccount(SavedPaymentMethod method, Guid? credentialsStoreId) =>
        method.StoreId == credentialsStoreId || IsLegacyStoreScope(method);

    /// <summary>
    /// Records the store scope of the provider configuration that owns the vaulted token and marks it authoritative.
    /// </summary>
    private static void StampStoreScope(SavedPaymentMethod method, Guid? providerSettingStoreId)
    {
        method.StoreId = providerSettingStoreId;

        // Copy rather than mutate: at creation the dictionary still belongs to the provider result / caller parameters.
        method.ExtendedData = new Dictionary<string, object>(method.ExtendedData)
        {
            [Constants.ExtendedDataKeys.SavedPaymentMethodStoreScopeStamped] = true
        };
    }

    /// <summary>
    /// Filters saved payment methods to those whose vaulted provider credential scope (<see cref="SavedPaymentMethod.StoreId"/>)
    /// matches the active store's effective provider setting, preventing cross-store token leakage or invalid charges.
    /// Legacy rows (see <see cref="IsLegacyStoreScope"/>) are kept under whichever setting is effective.
    /// </summary>
    private async Task<List<SavedPaymentMethod>> FilterMethodsForActiveStoreAsync(
        List<SavedPaymentMethod> methods,
        CancellationToken cancellationToken)
    {
        if (methods.Count == 0 || storeContext == null)
        {
            return methods;
        }

        var filter = storeContext.GetScopeFilter();
        if (filter.IsUnrestrictedAllStores)
        {
            return methods;
        }

        if (filter.IsAllStores && filter.AllowedStoreIds != null)
        {
            return methods.Where(m => m.StoreId.MatchesStoreScope(filter)).ToList();
        }

        var effectiveStoreIdByProvider = new Dictionary<string, (bool HasSetting, Guid? SettingStoreId)>(StringComparer.OrdinalIgnoreCase);
        foreach (var providerAlias in methods.Select(m => m.ProviderAlias).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var registeredProvider = await providerManager.GetProviderAsync(
                providerAlias,
                requireEnabled: false,
                cancellationToken);
            effectiveStoreIdByProvider[providerAlias] = registeredProvider?.Setting != null
                ? (true, registeredProvider.Setting.CredentialsStoreId)
                : (false, null);
        }

        var activeStoreId = !filter.IsDefaultStore && filter.StoreId != Guid.Empty
            ? filter.StoreId
            : (Guid?)null;

        return methods.Where(m =>
        {
            if (effectiveStoreIdByProvider.TryGetValue(m.ProviderAlias, out var info) && info.HasSetting)
            {
                return m.StoreId == info.SettingStoreId || IsLegacyStoreScope(m);
            }

            return !m.StoreId.HasValue || (activeStoreId.HasValue && m.StoreId == activeStoreId);
        }).ToList();
    }

    // =====================================================
    // Vault Setup Flow
    // =====================================================

    /// <inheritdoc />
    public async Task<CrudResult<VaultSetupResult>> CreateSetupSessionAsync(
        CreateVaultSetupParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<VaultSetupResult>();

        // Validate customer exists
        var customer = await customerService.GetByIdAsync(parameters.CustomerId, cancellationToken);
        if (customer == null)
        {
            result.AddErrorMessage("Customer not found.");
            return result;
        }

        // Get provider
        var registeredProvider = await providerManager.GetProviderAsync(
            parameters.ProviderAlias, requireEnabled: true, cancellationToken);

        if (registeredProvider == null)
        {
            result.AddErrorMessage($"Payment provider '{parameters.ProviderAlias}' not found or not enabled.");
            return result;
        }

        var provider = registeredProvider.Provider;

        // Check vault support
        if (!provider.Metadata.SupportsVaultedPayments)
        {
            result.AddErrorMessage($"Payment provider '{parameters.ProviderAlias}' does not support vaulted payments.");
            return result;
        }

        // Check vault is enabled
        if (registeredProvider.Setting?.IsVaultingEnabled != true)
        {
            result.AddErrorMessage($"Vaulting is not enabled for provider '{parameters.ProviderAlias}'.");
            return result;
        }

        // Create setup session
        var setupRequest = new VaultSetupRequest
        {
            CustomerId = parameters.CustomerId,
            CustomerEmail = customer.Email,
            CustomerName = $"{customer.FirstName} {customer.LastName}".Trim(),
            MethodAlias = parameters.MethodAlias,
            ReturnUrl = parameters.ReturnUrl,
            CancelUrl = parameters.CancelUrl,
            IpAddress = parameters.IpAddress
        };

        var setupResult = await provider.CreateVaultSetupSessionAsync(setupRequest, cancellationToken);

        if (!setupResult.Success)
        {
            result.AddErrorMessage(setupResult.ErrorMessage ?? "Failed to create vault setup session.");
            return result;
        }

        RecordVaultSetupBinding(parameters.ProviderAlias, setupResult.SetupSessionId, parameters.CustomerId);

        result.ResultObject = setupResult;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<SavedPaymentMethod>> ConfirmSetupAsync(
        ConfirmVaultSetupParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<SavedPaymentMethod>();

        if (parameters.CustomerId == Guid.Empty)
        {
            result.AddErrorMessage("CustomerId is required.");
            return result;
        }

        string? bindingKey = null;
        if (!string.IsNullOrWhiteSpace(parameters.SetupSessionId))
        {
            bindingKey = BuildVaultSetupBindingKey(parameters.ProviderAlias, parameters.SetupSessionId);
            if (VaultSetupBindings.TryGetValue(bindingKey, out var binding) &&
                binding.ExpiresAtUtc > DateTime.UtcNow &&
                binding.CustomerId != parameters.CustomerId)
            {
                logger.LogWarning(
                    "Blocked cross-customer vault setup confirmation for provider {ProviderAlias}: session belonged to customer {OwnerId} but caller was {CallerId}.",
                    parameters.ProviderAlias,
                    binding.CustomerId,
                    parameters.CustomerId);
                result.AddErrorMessage("Vault setup session does not belong to this customer.");
                return result;
            }
        }

        // Get provider
        var registeredProvider = await providerManager.GetProviderAsync(
            parameters.ProviderAlias, requireEnabled: true, cancellationToken);

        if (registeredProvider == null)
        {
            result.AddErrorMessage($"Payment provider '{parameters.ProviderAlias}' not found or not enabled.");
            return result;
        }

        var provider = registeredProvider.Provider;

        // Check vault support
        if (!provider.Metadata.SupportsVaultedPayments)
        {
            result.AddErrorMessage($"Payment provider '{parameters.ProviderAlias}' does not support vaulted payments.");
            return result;
        }

        // Check vault is enabled
        if (registeredProvider.Setting?.IsVaultingEnabled != true)
        {
            result.AddErrorMessage($"Vaulting is not enabled for provider '{parameters.ProviderAlias}'.");
            return result;
        }

        // Confirm with provider
        var confirmRequest = new VaultConfirmRequest
        {
            CustomerId = parameters.CustomerId,
            SetupSessionId = parameters.SetupSessionId,
            PaymentMethodToken = parameters.PaymentMethodToken,
            ProviderCustomerId = parameters.ProviderCustomerId,
            RedirectParams = parameters.RedirectParams,
            SetAsDefault = parameters.SetAsDefault
        };

        var confirmResult = await provider.ConfirmVaultSetupAsync(confirmRequest, cancellationToken);

        if (!confirmResult.Success)
        {
            result.AddErrorMessage(confirmResult.ErrorMessage ?? "Failed to confirm vault setup.");
            return result;
        }

        if (bindingKey != null)
        {
            VaultSetupBindings.TryRemove(bindingKey, out _);
        }

        // Create saved payment method scoped to the provider configuration that vaulted it
        var savedMethod = factory.CreateFromVaultConfirmation(
            parameters.CustomerId,
            parameters.ProviderAlias,
            confirmResult,
            parameters.IpAddress,
            parameters.SetAsDefault);
        StampStoreScope(savedMethod, registeredProvider.Setting?.CredentialsStoreId);

        // Save to database
        return await SavePaymentMethodAsync(savedMethod, parameters.SetAsDefault, cancellationToken);
    }

    // =====================================================
    // Save During Checkout
    // =====================================================

    /// <inheritdoc />
    public async Task<CrudResult<SavedPaymentMethod>> SaveFromCheckoutAsync(
        SavePaymentMethodFromCheckoutParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var registeredProvider = await providerManager.GetProviderAsync(
            parameters.ProviderAlias, requireEnabled: false, cancellationToken);
        var savedMethod = factory.CreateFromCheckout(parameters);
        StampStoreScope(savedMethod, registeredProvider?.Setting?.CredentialsStoreId);
        return await SavePaymentMethodAsync(savedMethod, parameters.SetAsDefault, cancellationToken);
    }

    /// <summary>
    /// Internal method to save a payment method to the database idempotently.
    /// Updates an existing matching (CustomerId, StoreId, ProviderAlias, ProviderMethodId) record
    /// instead of failing with a unique-index <see cref="DbUpdateException"/>, and updates the customer's existing
    /// record for the same card (see <see cref="FindSameInstrumentAsync"/>) instead of adding a duplicate: providers
    /// issue a new token every time a card is entered, so the token alone cannot tell.
    /// </summary>
    private async Task<CrudResult<SavedPaymentMethod>> SavePaymentMethodAsync(
        SavedPaymentMethod savedMethod,
        bool setAsDefault,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<SavedPaymentMethod>();

        // Pre-check outside the write transaction so we only publish Creating/Created for genuinely new records.
        bool alreadyExists;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            alreadyExists = await readScope.ExecuteWithContextAsync(async db =>
                await db.SavedPaymentMethods
                    .AsNoTracking()
                    .AnyAsync(m =>
                        m.CustomerId == savedMethod.CustomerId &&
                        m.StoreId == savedMethod.StoreId &&
                        m.ProviderAlias == savedMethod.ProviderAlias &&
                        m.ProviderMethodId == savedMethod.ProviderMethodId,
                        cancellationToken) ||
                await FindSameInstrumentAsync(db, savedMethod, asNoTracking: true, cancellationToken) != null);
            readScope.Complete();
        }

        if (!alreadyExists)
        {
            var creatingNotification = new SavedPaymentMethodCreatingNotification(savedMethod);
            if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
            {
                result.AddErrorMessage(creatingNotification.CancelReason ?? "Operation cancelled.");
                return result;
            }
        }

        SavedPaymentMethod persisted;
        bool wasCreated;
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            (persisted, wasCreated) = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var existing = await db.SavedPaymentMethods
                    .FirstOrDefaultAsync(m =>
                        m.CustomerId == savedMethod.CustomerId &&
                        m.StoreId == savedMethod.StoreId &&
                        m.ProviderAlias == savedMethod.ProviderAlias &&
                        m.ProviderMethodId == savedMethod.ProviderMethodId,
                        cancellationToken);

                // The same card entered again: keep the one record and move it to the new provider token.
                if (existing == null)
                {
                    existing = await FindSameInstrumentAsync(db, savedMethod, asNoTracking: false, cancellationToken);
                    if (existing != null)
                    {
                        ReplaceProviderMethodId(existing, savedMethod);
                    }
                }

                // If setting as default, clear existing defaults within the same provider store scope
                if (setAsDefault)
                {
                    var existingDefaults = await db.SavedPaymentMethods
                        .Where(m => m.CustomerId == savedMethod.CustomerId &&
                                    m.StoreId == savedMethod.StoreId &&
                                    m.IsDefault &&
                                    (existing == null || m.Id != existing.Id))
                        .ToListAsync(cancellationToken);

                    foreach (var other in existingDefaults)
                    {
                        other.IsDefault = false;
                        other.DateUpdated = DateTime.UtcNow;
                    }
                }

                if (existing != null)
                {
                    if (!string.IsNullOrWhiteSpace(savedMethod.ProviderCustomerId))
                    {
                        existing.ProviderCustomerId = savedMethod.ProviderCustomerId;
                    }

                    if (!string.IsNullOrWhiteSpace(savedMethod.CardBrand))
                    {
                        existing.CardBrand = savedMethod.CardBrand;
                    }

                    if (!string.IsNullOrWhiteSpace(savedMethod.Last4))
                    {
                        existing.Last4 = savedMethod.Last4;
                    }

                    if (savedMethod.ExpiryMonth.HasValue)
                    {
                        existing.ExpiryMonth = savedMethod.ExpiryMonth;
                    }

                    if (savedMethod.ExpiryYear.HasValue)
                    {
                        existing.ExpiryYear = savedMethod.ExpiryYear;
                    }

                    if (!string.IsNullOrWhiteSpace(savedMethod.BillingName))
                    {
                        existing.BillingName = savedMethod.BillingName;
                    }

                    if (!string.IsNullOrWhiteSpace(savedMethod.BillingEmail))
                    {
                        existing.BillingEmail = savedMethod.BillingEmail;
                    }

                    if (!string.IsNullOrWhiteSpace(savedMethod.DisplayLabel))
                    {
                        existing.DisplayLabel = savedMethod.DisplayLabel;
                    }

                    if (setAsDefault)
                    {
                        existing.IsDefault = true;
                    }

                    if (savedMethod.ConsentDateUtc.HasValue)
                    {
                        existing.ConsentDateUtc = savedMethod.ConsentDateUtc;
                    }

                    if (!string.IsNullOrWhiteSpace(savedMethod.ConsentIpAddress))
                    {
                        existing.ConsentIpAddress = savedMethod.ConsentIpAddress;
                    }

                    existing.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken);
                    return (existing, false);
                }

                db.SavedPaymentMethods.Add(savedMethod);
                await db.SaveChangesAsync(cancellationToken);
                return (savedMethod, true);
            });
            scope.Complete();
        }
        catch (DbUpdateException ex)
        {
            // Concurrent confirmation race on the unique (CustomerId, StoreId, ProviderAlias, ProviderMethodId) index.
            SavedPaymentMethod? raced;
            using (var lookupScope = efCoreScopeProvider.CreateScope())
            {
                raced = await lookupScope.ExecuteWithContextAsync(async db =>
                    await db.SavedPaymentMethods
                        .AsNoTracking()
                        .FirstOrDefaultAsync(m =>
                            m.CustomerId == savedMethod.CustomerId &&
                            m.StoreId == savedMethod.StoreId &&
                            m.ProviderAlias == savedMethod.ProviderAlias &&
                            m.ProviderMethodId == savedMethod.ProviderMethodId,
                            cancellationToken));
                lookupScope.Complete();
            }

            if (raced != null)
            {
                if (setAsDefault && !raced.IsDefault)
                {
                    var promoted = await SetDefaultAsync(raced.Id, cancellationToken);
                    if (promoted.Success && promoted.ResultObject != null)
                    {
                        raced = promoted.ResultObject;
                    }
                }

                result.ResultObject = raced;
                return result;
            }

            logger.LogWarning(
                ex,
                "Failed to persist saved payment method for customer {CustomerId} and provider {ProviderAlias}.",
                savedMethod.CustomerId,
                savedMethod.ProviderAlias);
            result.AddErrorMessage("Unable to save payment method. Please try again.");
            return result;
        }

        // Publish created notification with CancellationToken.None and fault isolation
        if (wasCreated)
        {
            try
            {
                await notificationPublisher.PublishAsync(
                    new SavedPaymentMethodCreatedNotification(persisted), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error publishing SavedPaymentMethodCreatedNotification for {Id}.", persisted.Id);
            }
        }

        result.ResultObject = persisted;
        return result;
    }

    // =====================================================
    // Manage
    // =====================================================

    /// <inheritdoc />
    public async Task<CrudResult<SavedPaymentMethod>> SetDefaultAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<SavedPaymentMethod>();

        using var scope = efCoreScopeProvider.CreateScope();
        var savedMethod = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var method = await db.SavedPaymentMethods
                .FirstOrDefaultAsync(m => m.Id == id, cancellationToken);

            if (method == null)
                return null;

            // Clear other defaults for this customer within the same provider store scope
            var otherDefaults = await db.SavedPaymentMethods
                .Where(m => m.CustomerId == method.CustomerId &&
                            m.StoreId == method.StoreId &&
                            m.IsDefault &&
                            m.Id != id)
                .ToListAsync(cancellationToken);

            foreach (var other in otherDefaults)
            {
                other.IsDefault = false;
                other.DateUpdated = DateTime.UtcNow;
            }

            // Set this as default
            method.IsDefault = true;
            method.DateUpdated = DateTime.UtcNow;

            await db.SaveChangesAsync(cancellationToken);
            return method;
        });
        scope.Complete();

        if (savedMethod == null)
        {
            result.AddErrorMessage("Saved payment method not found.");
            return result;
        }

        result.ResultObject = savedMethod;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        // Get the saved method
        var savedMethod = await GetPaymentMethodAsync(id, cancellationToken);
        if (savedMethod == null)
        {
            result.AddErrorMessage("Saved payment method not found.");
            return result;
        }

        // Publish deleting notification
        var deletingNotification = new SavedPaymentMethodDeletingNotification(savedMethod);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, cancellationToken))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Operation cancelled.");
            return result;
        }

        // Delete from provider inside the owning store's provider scope (or Global when StoreId is null).
        // A legacy row's owning scope is unknown, so it is revoked under the caller's ambient store scope and that
        // scope's effective provider setting (the store the customer or admin is acting in).
        var isLegacyStoreScope = IsLegacyStoreScope(savedMethod);
        var deleteStoreScopeTarget = isLegacyStoreScope
            ? null
            : await storeContext.ResolveStoreScopeTargetAsync(
                savedMethod.StoreId,
                multiStoreService,
                cancellationToken);
        using (storeContext.BeginResolvedStoreScope(deleteStoreScopeTarget))
        {
            var registeredProvider = await providerManager.GetProviderAsync(
                savedMethod.ProviderAlias, requireEnabled: false, cancellationToken);

            if (registeredProvider == null)
            {
                logger.LogWarning(
                    "Payment provider {Provider} could not be resolved when revoking vaulted method {MethodId}. Removing local record.",
                    savedMethod.ProviderAlias,
                    savedMethod.Id);
                result.AddWarningMessage(
                    $"Payment provider '{savedMethod.ProviderAlias}' is unavailable; vaulted token could not be remotely revoked.");
            }
            else if (!isLegacyStoreScope &&
                     registeredProvider.Setting != null &&
                     registeredProvider.Setting.CredentialsStoreId != savedMethod.StoreId)
            {
                logger.LogWarning(
                    "Skipping remote revocation for vaulted method {MethodId} ({Provider}): active provider setting scope {ProviderStoreId} does not match method scope {MethodStoreId}. Removing local record.",
                    savedMethod.Id,
                    savedMethod.ProviderAlias,
                    registeredProvider.Setting.CredentialsStoreId,
                    savedMethod.StoreId);
                result.AddWarningMessage(
                    $"Vaulted payment method store configuration no longer matches active provider '{savedMethod.ProviderAlias}'; remote token could not be revoked.");
            }
            else
            {
                try
                {
                    var remoteRevoked = await registeredProvider.Provider.DeleteVaultedMethodAsync(
                        savedMethod.ProviderMethodId,
                        savedMethod.ProviderCustomerId,
                        cancellationToken);

                    if (!remoteRevoked)
                    {
                        logger.LogWarning(
                            "Payment provider {Provider} returned false when deleting vaulted method {MethodId}. Continuing with database deletion.",
                            savedMethod.ProviderAlias,
                            savedMethod.Id);
                        result.AddWarningMessage(
                            $"Payment provider '{savedMethod.ProviderAlias}' did not confirm remote revocation of vaulted payment method.");
                    }
                }
                catch (Exception ex)
                {
                    // Log and attach warning so callers (e.g., GDPR erasure) record remote revocation failure,
                    // while still removing the local record.
                    logger.LogWarning(ex,
                        "Failed to delete vaulted method from provider {Provider}. Continuing with database deletion.",
                        savedMethod.ProviderAlias);
                    result.AddWarningMessage(
                        $"Failed to remotely revoke vaulted payment method from provider '{savedMethod.ProviderAlias}': {ex.Message}");
                }

                // Earlier provider tokens of the same card that this record replaced are revoked with it.
                foreach (var supersededProviderMethodId in GetSupersededProviderMethodIds(savedMethod))
                {
                    try
                    {
                        if (!await registeredProvider.Provider.DeleteVaultedMethodAsync(
                                supersededProviderMethodId,
                                savedMethod.ProviderCustomerId,
                                cancellationToken))
                        {
                            logger.LogWarning(
                                "Payment provider {Provider} returned false when deleting an earlier token of vaulted method {MethodId}.",
                                savedMethod.ProviderAlias,
                                savedMethod.Id);
                            result.AddWarningMessage(
                                $"Payment provider '{savedMethod.ProviderAlias}' did not confirm remote revocation of an earlier token of this payment method.");
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex,
                            "Failed to delete an earlier token of vaulted method {MethodId} from provider {Provider}.",
                            savedMethod.Id,
                            savedMethod.ProviderAlias);
                        result.AddWarningMessage(
                            $"Failed to remotely revoke an earlier token of this payment method from provider '{savedMethod.ProviderAlias}': {ex.Message}");
                    }
                }
            }
        }

        // Delete from database and promote a remaining valid method if the default was deleted
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var method = await db.SavedPaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == id, cancellationToken);

                if (method != null)
                {
                    var wasDefault = method.IsDefault;
                    var customerId = method.CustomerId;
                    var storeId = method.StoreId;

                    db.SavedPaymentMethods.Remove(method);
                    await db.SaveChangesAsync(cancellationToken);

                    if (wasDefault)
                    {
                        var remaining = await db.SavedPaymentMethods
                            .Where(m => m.CustomerId == customerId && m.StoreId == storeId)
                            .OrderByDescending(m => m.DateCreated)
                            .ToListAsync(cancellationToken);

                        var replacement = remaining.FirstOrDefault(m =>
                                !SavedPaymentMethodExpiryHelper.IsExpired(m.ExpiryMonth, m.ExpiryYear))
                            ?? remaining.FirstOrDefault();

                        if (replacement != null && !replacement.IsDefault)
                        {
                            replacement.IsDefault = true;
                            replacement.DateUpdated = DateTime.UtcNow;
                            await db.SaveChangesAsync(cancellationToken);
                        }
                    }
                }
                return true;
            });
            scope.Complete();
        }

        // Publish deleted notification with CancellationToken.None and fault isolation
        try
        {
            await notificationPublisher.PublishAsync(
                new SavedPaymentMethodDeletedNotification(savedMethod), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error publishing SavedPaymentMethodDeletedNotification for {Id}.", savedMethod.Id);
        }

        result.ResultObject = true;
        return result;
    }

    // =====================================================
    // Charge
    // =====================================================

    /// <inheritdoc />
    public async Task<CrudResult<PaymentResult>> ChargeAsync(
        ChargeSavedMethodParameters parameters,
        CancellationToken cancellationToken = default)
    {
        // The same key for all 3D Secure steps of a payment. The gateway gets each step's own key.
        var idempotencyKey = PaymentAttempts.GetKey(parameters.IdempotencyKey);
        var result = new CrudResult<PaymentResult>();

        // Get saved method
        var savedMethod = await GetPaymentMethodAsync(parameters.SavedPaymentMethodId, cancellationToken);
        if (savedMethod == null)
        {
            result.AddErrorMessage("Saved payment method not found.");
            return result;
        }

        // Get invoice first so we can resolve the invoice's store scope before selecting payment provider credentials
        Invoice? invoice;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoice = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.Id == parameters.InvoiceId, cancellationToken));
            scope.Complete();
        }

        if (invoice == null)
        {
            result.AddErrorMessage("Invoice not found.");
            return result;
        }

        if (savedMethod.CustomerId != invoice.CustomerId)
        {
            result.AddErrorMessage("Saved payment method does not belong to the invoice customer.");
            return result;
        }

        var invoiceStoreScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            invoice.StoreId,
            multiStoreService,
            cancellationToken);
        using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(invoiceStoreScopeTarget);

        // Get provider within the invoice's store scope
        var registeredProvider = await providerManager.GetProviderAsync(
            savedMethod.ProviderAlias, requireEnabled: true, cancellationToken);

        if (registeredProvider == null)
        {
            result.AddErrorMessage($"Payment provider '{savedMethod.ProviderAlias}' not found or not enabled.");
            return result;
        }

        if (!registeredProvider.Provider.Metadata.SupportsVaultedPayments)
        {
            result.AddErrorMessage($"Payment provider '{savedMethod.ProviderAlias}' does not support vaulted payments.");
            return result;
        }

        if (registeredProvider.Setting?.IsVaultingEnabled != true)
        {
            result.AddErrorMessage($"Vaulting is not enabled for provider '{savedMethod.ProviderAlias}'.");
            return result;
        }

        // Stamped rows are strictly bound to their provider store scope. A legacy row (scope unknown) is let through to
        // the gateway under the invoice store's effective setting and adopted into that scope only if the charge succeeds.
        var providerSettingStoreId = registeredProvider.Setting.CredentialsStoreId;
        var isLegacyStoreScope = IsLegacyStoreScope(savedMethod);
        if (!isLegacyStoreScope && savedMethod.StoreId != providerSettingStoreId)
        {
            logger.LogWarning(
                "Blocked cross-store vaulted charge on invoice {InvoiceId}: saved method {MethodId} belongs to provider store {MethodStoreId}, but invoice store uses provider setting {ProviderStoreId}.",
                invoice.Id,
                savedMethod.Id,
                savedMethod.StoreId,
                providerSettingStoreId);
            result.AddErrorMessage("Saved payment method is not valid for this store's payment provider configuration.");
            return result;
        }

        var amount = parameters.Amount ?? invoice.Total;
        if (amount <= 0)
        {
            result.AddErrorMessage("Invalid charge amount.");
            return result;
        }

        return await InvoicePaymentLocks.ExecuteLockedAsync(parameters.InvoiceId, async () =>
        {
            var hasProcessingMarker = false;
            PaymentAttemptClaim? claim = null;

            try
            {
            // Apply idempotency guard for off-session/vaulted charges inside the per-invoice lock.
            // This provides consistent duplicate protection across all providers.
            if (!string.IsNullOrEmpty(idempotencyKey))
            {
                var cachedResult = await idempotencyService.GetCachedPaymentResultAsync(
                    idempotencyKey,
                    cancellationToken);

                if (cachedResult != null)
                {
                    var cachedInvoiceId = cachedResult.InvoiceId
                        ?? await GetExistingPaymentInvoiceIdByIdempotencyKeyAsync(idempotencyKey, cancellationToken);

                    if (cachedInvoiceId.HasValue && cachedInvoiceId.Value != parameters.InvoiceId)
                    {
                        logger.LogWarning(
                            "Vaulted payment idempotency key {Key} is already associated with invoice {ExistingInvoiceId}; rejecting charge for invoice {RequestedInvoiceId}.",
                            idempotencyKey, cachedInvoiceId.Value, parameters.InvoiceId);
                        result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                        return result;
                    }

                    result.ResultObject = cachedResult;
                    if (cachedResult.Success)
                        result.AddSuccessMessage("Payment already processed (idempotent request).");
                    else
                        result.AddErrorMessage(cachedResult.ErrorMessage ?? "Payment previously failed.");
                    return result;
                }

                var existingInvoiceId = await GetExistingPaymentInvoiceIdByIdempotencyKeyAsync(
                    idempotencyKey,
                    cancellationToken);
                if (existingInvoiceId.HasValue && existingInvoiceId.Value != parameters.InvoiceId)
                {
                    logger.LogWarning(
                        "Vaulted payment idempotency key {Key} is already associated with invoice {ExistingInvoiceId}; rejecting charge for invoice {RequestedInvoiceId}.",
                        idempotencyKey, existingInvoiceId.Value, parameters.InvoiceId);
                    result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                    return result;
                }

                if (!await idempotencyService.TryMarkAsProcessingAsync(idempotencyKey, cancellationToken))
                {
                    result.AddErrorMessage("Payment is already being processed. Please wait.");
                    return result;
                }

                hasProcessingMarker = true;
            }

            if (!parameters.AllowAlreadyPaidInvoice)
            {
                var payableError = await CheckInvoicePayableInsideLockAsync(parameters.InvoiceId, cancellationToken);
                if (payableError != null)
                {
                    logger.LogWarning(
                        "Blocking vaulted charge for invoice {InvoiceId}: {Reason}",
                        parameters.InvoiceId, payableError);
                    result.AddErrorMessage(payableError);
                    return result;
                }
            }

            var chargeRequest = new ChargeVaultedMethodRequest
            {
                InvoiceId = parameters.InvoiceId,
                CustomerId = savedMethod.CustomerId,
                ProviderMethodId = savedMethod.ProviderMethodId,
                ProviderCustomerId = savedMethod.ProviderCustomerId,
                Amount = amount,
                CurrencyCode = invoice.CurrencyCode,
                Description = parameters.Description,
                IdempotencyKey = PaymentIdempotencyKeyHelper.Normalize(parameters.IdempotencyKey),
                ConfirmedPaymentIntentId = parameters.ConfirmedPaymentIntentId
            };

            PaymentResult paymentResult;
            if (UnrecordedGatewayCharges.Find(idempotencyKey) is { } unrecordedCharge)
            {
                if (unrecordedCharge.InvoiceId != parameters.InvoiceId)
                {
                    result.AddErrorMessage("Idempotency key has already been used for a different invoice.");
                    return result;
                }

                logger.LogWarning(
                    "Saved card charge {TransactionId} for invoice {InvoiceId} succeeded earlier but was not recorded; recording it for idempotency key {Key} instead of charging again.",
                    unrecordedCharge.TransactionId,
                    parameters.InvoiceId,
                    idempotencyKey);
                paymentResult = unrecordedCharge.PaymentResult ?? PaymentResult.Completed(unrecordedCharge.TransactionId, unrecordedCharge.Amount);
            }
            else
            {
                // Save that this payment is being made before the gateway hears about it
                claim = await _attempts.StartAsync(
                    new PaymentAttemptRequest
                    {
                        InvoiceId = parameters.InvoiceId,
                        ProviderAlias = savedMethod.ProviderAlias,
                        Key = idempotencyKey ?? PaymentAttempts.GetDerivedKey(savedMethod.ProviderAlias),
                        IsClientKey = idempotencyKey != null && !parameters.IsServerKey,
                        IsConfirmation = !string.IsNullOrWhiteSpace(parameters.ConfirmedPaymentIntentId),
                        IsExtraCharge = parameters.AllowAlreadyPaidInvoice,
                        References = [parameters.ConfirmedPaymentIntentId]
                    },
                    cancellationToken);
                if (claim.Refusal is { } refusal)
                {
                    claim = null;
                    result.ResultObject = refusal;
                    result.AddErrorMessage(refusal.ErrorMessage ?? "Payment failed.");
                    return result;
                }

                // Another server may have saved a payment since the check above
                if (!parameters.AllowAlreadyPaidInvoice &&
                    await CheckInvoicePayableInsideLockAsync(parameters.InvoiceId, cancellationToken) is { } paidMeanwhile)
                {
                    result.AddErrorMessage(paidMeanwhile);
                    return result;
                }

                var answer = await GatewayCallBudget.RunAsync(
                    token => registeredProvider.Provider.ChargeVaultedMethodAsync(chargeRequest, token),
                    message => PaymentResult.TransientFailure(message),
                    logger,
                    $"Saved card payment for invoice {parameters.InvoiceId} via {savedMethod.ProviderAlias}");
                paymentResult = await _attempts.FinishAsync(claim, answer);
                claim = null;
            }

            result.ResultObject = paymentResult;

            if (paymentResult.Success &&
                paymentResult.Status is PaymentResultStatus.Completed or PaymentResultStatus.Authorized)
            {
                // Completed or authorized vaulted charge has moved/held funds at the provider: never let caller disconnect
                // abort metadata updates or payment persistence.
                var postChargeCt = CancellationToken.None;
                var captureStatus = paymentResult.Status == PaymentResultStatus.Authorized
                    ? PaymentCaptureStatus.Authorized
                    : PaymentCaptureStatus.Captured;

                // Update last used date (best-effort; UpdateLastUsedAsync handles its own errors)
                await UpdateLastUsedAsync(savedMethod.Id, postChargeCt);

                // When requested, record the payment BEFORE releasing the per-invoice lock so concurrent
                // payment attempts on the same invoice cannot race between provider charge and DB write.
                if (parameters.RecordPaymentInsideLock && paymentService != null)
                {
                    var transactionId = !string.IsNullOrWhiteSpace(paymentResult.TransactionId)
                        ? paymentResult.TransactionId
                        : !string.IsNullOrWhiteSpace(parameters.FallbackTransactionId)
                            ? parameters.FallbackTransactionId
                            : $"saved_{Guid.NewGuid():N}";
                    var recordedAmount = paymentResult.Amount.HasValue && paymentResult.Amount.Value > 0m
                        ? paymentResult.Amount.Value
                        : amount;
                    var hasSettlementData = !string.IsNullOrWhiteSpace(paymentResult.SettlementCurrency) ||
                                            paymentResult.SettlementExchangeRate.HasValue ||
                                            paymentResult.SettlementAmount.HasValue;

                    var payment = new RecordPaymentParameters
                    {
                        InvoiceId = parameters.InvoiceId,
                        ProviderAlias = savedMethod.ProviderAlias,
                        MethodDisplayName = savedMethod.DisplayLabel,
                        TransactionId = transactionId,
                        GatewayReference = paymentResult.GatewayReference,
                        IdempotencyKey = idempotencyKey,
                        Amount = recordedAmount,
                        Description = parameters.PaymentRecordDescription ?? parameters.Description,
                        CaptureStatus = captureStatus,
                        SettlementCurrencyCode = paymentResult.SettlementCurrency,
                        SettlementExchangeRate = paymentResult.SettlementExchangeRate,
                        SettlementAmount = paymentResult.SettlementAmount,
                        SettlementExchangeRateSource = hasSettlementData ? savedMethod.ProviderAlias : null,
                        RiskScore = paymentResult.RiskScore,
                        RiskScoreSource = paymentResult.RiskScoreSource,
                        PaymentResult = paymentResult,
                        Refunds = paymentResult.Refunds
                    };

                    CrudResult<Payment> recordResult;
                    try
                    {
                        recordResult = await paymentService.RecordPaymentAsync(payment, postChargeCt);
                    }
                    catch (Exception recordEx)
                    {
                        logger.LogError(
                            recordEx,
                            "Saved payment charge succeeded for invoice {InvoiceId} (TransactionId={TransactionId}) but RecordPaymentAsync threw an exception.",
                            parameters.InvoiceId,
                            transactionId);
                        recordResult = new CrudResult<Payment>();
                        recordResult.AddErrorMessage($"Failed to record payment: {recordEx.Message}");
                    }

                    parameters.OnPaymentRecorded?.Invoke(recordResult);

                    if (recordResult.Success)
                    {
                        // RecordPaymentAsync durably committed and cached the idempotency result.
                        hasProcessingMarker = false;
                        if (idempotencyKey != null)
                        {
                            UnrecordedGatewayCharges.Forget(idempotencyKey);
                        }
                    }
                    else
                    {
                        // The charge stands. Unless the order has it already, a retry with this key must record it, not charge again.
                        if (await _attempts.EndIfRecordedElsewhereAsync(payment))
                        {
                            result.ResultObject = PaymentResult.TransientFailure("This payment was already received for an earlier version of the order.");
                        }
                        else
                        {
                            if (idempotencyKey != null)
                            {
                                UnrecordedGatewayCharges.Remember(idempotencyKey, payment);
                            }

                            await _attempts.MarkUnsavedAsync(parameters.InvoiceId, savedMethod.ProviderAlias, idempotencyKey, paymentResult);
                        }

                        // Keep hasProcessingMarker = true so finally releases the processing marker instead
                        // of blocking retries for 5 minutes, and propagate the recording error onto result.
                        var recordErrors = recordResult.Messages
                            .Where(m => m.ResultMessageType == Shared.Models.Enums.ResultMessageType.Error && !string.IsNullOrWhiteSpace(m.Message))
                            .Select(m => m.Message!)
                            .ToList();

                        if (recordErrors.Count > 0)
                        {
                            foreach (var err in recordErrors)
                            {
                                result.AddErrorMessage(err);
                            }
                        }
                        else
                        {
                            result.AddErrorMessage("Payment succeeded at the provider but failed to record.");
                        }
                    }
                }
                else
                {
                    // Caller owns recording the payment after ChargeAsync returns; keep the processing marker
                    // active until RecordPaymentAsync caches the payment result.
                    hasProcessingMarker = false;
                }

                // The gateway accepted the token under this provider configuration, which settles a legacy row's
                // unknown store scope. Best-effort and deliberately last: AdoptLegacyStoreScopeAsync handles its own
                // errors and must never get in the way of recording the payment above.
                if (isLegacyStoreScope)
                {
                    await AdoptLegacyStoreScopeAsync(savedMethod.Id, providerSettingStoreId);
                }
            }
            else if (!paymentResult.Success)
            {
                // Failed/cancelled/requires-action charges are not durably recorded;
                // finally block releases the processing marker so retries are not blocked.
                result.AddErrorMessage(paymentResult.ErrorMessage ?? "Payment failed.");
            }
            // Note: when paymentResult.Success == true with non-Completed status (RequiresAction / Pending),
            // hasProcessingMarker remains true so finally clears it immediately rather than leaving a 5-minute lock.

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to charge saved payment method {SavedPaymentMethodId} for invoice {InvoiceId}",
                parameters.SavedPaymentMethodId,
                parameters.InvoiceId);

            result.AddErrorMessage($"Payment processing failed: {ex.Message}");
            return result;
        }
            finally
            {
                if (claim != null)
                {
                    await _attempts.CancelAsync(claim);
                }

                if (hasProcessingMarker && !string.IsNullOrEmpty(idempotencyKey))
                {
                    idempotencyService.ClearProcessingMarker(idempotencyKey);
                }
            }
        }, cancellationToken);
    }

    private async Task<Guid?> GetExistingPaymentInvoiceIdByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var existingInvoiceId = await scope.ExecuteWithContextAsync(async db =>
            await db.Payments
                .AsNoTracking()
                .Where(p => p.IdempotencyKey == idempotencyKey)
                .Select(p => (Guid?)p.InvoiceId)
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();
        return existingInvoiceId;
    }

    private async Task<string?> CheckInvoicePayableInsideLockAsync(
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var state = await scope.ExecuteWithContextAsync(async db =>
        {
            var inv = await db.Invoices
                .AsNoTracking()
                .Where(i => i.Id == invoiceId)
                .Select(i => new { i.IsDeleted, i.IsCancelled, i.Total, i.CurrencyCode })
                .FirstOrDefaultAsync(cancellationToken);

            if (inv == null)
            {
                return (Found: false, IsDeleted: false, IsCancelled: false, Total: 0m, CurrencyCode: string.Empty, Payments: (List<Payment>)[]);
            }

            var payments = await db.Payments
                .AsNoTracking()
                .Where(p => p.InvoiceId == invoiceId && p.PaymentSuccess)
                .ToListAsync(cancellationToken);

            return (Found: true, inv.IsDeleted, inv.IsCancelled, inv.Total, inv.CurrencyCode, Payments: payments);
        });
        scope.Complete();

        if (!state.Found)
        {
            return "Invoice not found.";
        }

        if (state.IsDeleted || state.IsCancelled)
        {
            return "Cannot process payment for a cancelled or deleted invoice.";
        }

        if (paymentService != null)
        {
            var statusDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = state.Payments,
                InvoiceTotal = state.Total,
                CurrencyCode = state.CurrencyCode
            });

            if (statusDetails.Status == InvoicePaymentStatus.Refunded)
            {
                return "This invoice has been refunded and cannot accept new payments.";
            }

            if (statusDetails.Status == InvoicePaymentStatus.ChargedBack)
            {
                return "This invoice has been charged back and cannot accept new payments.";
            }

            if (statusDetails.Status == InvoicePaymentStatus.Paid &&
                (state.Total > 0m || state.Payments.Count > 0))
            {
                return "This invoice has already been paid.";
            }

            if (statusDetails.TotalAuthorized > 0m &&
                state.Total > 0m &&
                statusDetails.TotalAuthorized >= statusDetails.BalanceDue)
            {
                return "This invoice already has an authorized payment awaiting capture.";
            }

            return null;
        }

        // Fallback when unit tests instantiate SavedPaymentMethodService without IPaymentService
        var totalPaid = state.Payments
            .Where(p => p.PaymentType == PaymentType.Payment)
            .Sum(p => p.Amount);
        var totalRefunded = state.Payments
            .Where(p => p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund)
            .Sum(p => Math.Abs(p.Amount));
        var totalChargedBack = state.Payments
            .Where(p => p.PaymentType == PaymentType.Chargeback)
            .Sum(p => Math.Abs(p.Amount));
        var netPayment = totalPaid - totalRefunded - totalChargedBack;

        if (totalChargedBack > 0m && netPayment <= 0m)
        {
            return "This invoice has been charged back and cannot accept new payments.";
        }

        if (totalRefunded > 0m && netPayment <= 0m)
        {
            return "This invoice has been refunded and cannot accept new payments.";
        }

        if (netPayment >= state.Total && (state.Total > 0m || state.Payments.Count > 0))
        {
            return "This invoice has already been paid.";
        }

        return null;
    }

    /// <summary>
    /// Update the DateLastUsed for a saved payment method.
    /// </summary>
    private async Task UpdateLastUsedAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var method = await db.SavedPaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == id, cancellationToken);

                if (method != null)
                {
                    method.DateLastUsed = DateTime.UtcNow;
                    method.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken);
                }
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            // Log but don't throw - this is non-critical
            logger.LogWarning(ex, "Failed to update DateLastUsed for saved payment method {Id}", id);
        }
    }

    /// <summary>
    /// Adopts a legacy saved payment method (see <see cref="IsLegacyStoreScope"/>) into the store scope of the
    /// provider setting it was just charged under. Runs after funds have moved, so it is never cancellable and
    /// never throws: a failure only leaves the row legacy, to be adopted by a later successful charge.
    /// </summary>
    private async Task AdoptLegacyStoreScopeAsync(Guid id, Guid? providerSettingStoreId)
    {
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var method = await db.SavedPaymentMethods
                    .FirstOrDefaultAsync(m => m.Id == id, CancellationToken.None);

                // Re-check on the tracked row: a concurrent charge may already have adopted it.
                if (method != null && IsLegacyStoreScope(method))
                {
                    StampStoreScope(method, providerSettingStoreId);
                    method.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                return true;
            });
            scope.Complete();
        }
        catch (DbUpdateException ex)
        {
            // Expected when the same provider token is already saved for this customer in that store scope (paired
            // filtered unique indexes on CustomerId, [StoreId,] ProviderAlias, ProviderMethodId): the scope's
            // transaction rolls back and the legacy row is left unstamped.
            logger.LogWarning(
                ex,
                "Could not adopt legacy saved payment method {Id} into provider store scope {ProviderStoreId}; it stays unstamped (an equivalent saved payment method probably already exists in that scope).",
                id,
                providerSettingStoreId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to adopt legacy saved payment method {Id} into provider store scope {ProviderStoreId}.",
                id,
                providerSettingStoreId);
        }
    }

    // =====================================================
    // Provider Customer Management
    // =====================================================

    /// <inheritdoc />
    public async Task<string?> GetOrCreateProviderCustomerIdAsync(
        Guid customerId,
        string providerAlias,
        CancellationToken cancellationToken = default)
    {
        // First check if we have an existing saved method with a provider customer ID
        var existingMethods = await GetCustomerPaymentMethodsAsync(customerId, cancellationToken);
        var methodWithCustomerId = existingMethods
            .FirstOrDefault(m => m.ProviderAlias == providerAlias && !string.IsNullOrEmpty(m.ProviderCustomerId));

        if (methodWithCustomerId != null)
            return methodWithCustomerId.ProviderCustomerId;

        // If provider requires customer ID but we don't have one, we'd need to create it
        // This is typically done during the vault setup flow, so return null here
        return null;
    }
}
