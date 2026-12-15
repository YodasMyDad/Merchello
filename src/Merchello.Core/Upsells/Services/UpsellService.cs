using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.UpsellNotifications;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Factories;
using Merchello.Core.Upsells.Extensions;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Service for managing upsell rules.
/// </summary>
public class UpsellService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    UpsellFactory upsellFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    IMemoryCache cache,
    IOptions<UpsellSettings> upsellSettings,
    ILogger<UpsellService> logger,
    ICacheService? cacheService = null,
    IStoreContext? storeContext = null) : IUpsellService
{
    private const string CacheKey = "merchello:upsells:active";
    private const string CacheTag = "upsells";
    private const int SqliteLockRetryAttempts = 4;
    private readonly UpsellSettings _settings = upsellSettings.Value;

    #region CRUD Operations

    /// <inheritdoc />
    public async Task<PaginatedList<UpsellRule>> QueryAsync(UpsellQueryParameters parameters, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.UpsellRules
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId);

            if (parameters.Status.HasValue)
                query = query.Where(r => r.Status == parameters.Status.Value);

            if (parameters.DisplayLocation.HasValue)
                query = query.Where(r => (r.DisplayLocation & parameters.DisplayLocation.Value) != 0);

            if (!string.IsNullOrWhiteSpace(parameters.SearchTerm))
            {
                var search = parameters.SearchTerm.Trim().ToLowerInvariant();
                query = query.Where(r => r.Name.ToLower().Contains(search));
            }

            query = parameters.OrderBy switch
            {
                UpsellOrderBy.Name => parameters.Descending
                    ? query.OrderByDescending(r => r.Name)
                    : query.OrderBy(r => r.Name),
                UpsellOrderBy.Priority => parameters.Descending
                    ? query.OrderByDescending(r => r.Priority)
                    : query.OrderBy(r => r.Priority),
                UpsellOrderBy.Status => parameters.Descending
                    ? query.OrderByDescending(r => r.Status)
                    : query.OrderBy(r => r.Status),
                _ => parameters.Descending
                    ? query.OrderByDescending(r => r.DateCreated)
                    : query.OrderBy(r => r.DateCreated)
            };

            var totalCount = await query.CountAsync(ct);
            var items = await query
                .Skip((parameters.Page - 1) * parameters.PageSize)
                .Take(parameters.PageSize)
                .ToListAsync(ct);

            return new PaginatedList<UpsellRule>(items, totalCount, parameters.Page, parameters.PageSize);
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<UpsellRule?> GetByIdAsync(Guid upsellRuleId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.UpsellRules
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .FirstOrDefaultAsync(r => r.Id == upsellRuleId, ct));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<UpsellRule>> CreateAsync(CreateUpsellParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<UpsellRule>();

        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            result.AddErrorMessage("Upsell rule name is required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.Heading))
        {
            result.AddErrorMessage("Upsell heading is required.");
            return result;
        }

        if (parameters.MaxProducts <= 0)
        {
            result.AddErrorMessage("Max products must be greater than 0.");
            return result;
        }

        if (parameters.EndsAt.HasValue && parameters.StartsAt.HasValue && parameters.EndsAt.Value <= parameters.StartsAt.Value)
        {
            result.AddErrorMessage("End date must be after start date.");
            return result;
        }

        if (parameters.CheckoutMode == CheckoutUpsellMode.PostPurchase &&
            !parameters.DisplayLocation.HasFlag(UpsellDisplayLocation.Confirmation))
        {
            result.AddErrorMessage("Post-purchase upsells must include the Confirmation display location.");
            return result;
        }

        var ruleValidationError = ValidateRules(parameters.TriggerRules, parameters.RecommendationRules, parameters.EligibilityRules);
        if (ruleValidationError != null)
        {
            result.AddErrorMessage(ruleValidationError);
            return result;
        }

        var rule = upsellFactory.Create(parameters);
        rule.StoreId = storeContext?.GetStampStoreId();

        var creatingNotification = new UpsellRuleCreatingNotification(rule);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, ct))
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Upsell rule creation cancelled.");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.UpsellRules.Add(rule);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        await InvalidateCacheAsync(ct);

        await notificationPublisher.PublishAsync(new UpsellRuleCreatedNotification(rule), ct);

        result.ResultObject = rule;
        result.AddSuccessMessage($"Upsell rule '{rule.Name}' created successfully.");
        logger.LogInformation("Created upsell rule {UpsellRuleId} - {UpsellRuleName}", rule.Id, rule.Name);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<UpsellRule>> UpdateAsync(Guid upsellRuleId, UpdateUpsellParameters parameters, CancellationToken ct = default)
    {
        var result = new CrudResult<UpsellRule>();

        UpsellRule? rule;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            rule = await readScope.ExecuteWithContextAsync(async db =>
                await db.UpsellRules
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == upsellRuleId, ct));
            readScope.Complete();
        }

        if (rule == null)
        {
            result.AddErrorMessage("Upsell rule not found.");
            return result;
        }

        // Validate updated fields before mutating or notifying
        if (parameters.Name != null && string.IsNullOrWhiteSpace(parameters.Name))
        {
            result.AddErrorMessage("Upsell rule name is required.");
            return result;
        }

        if (parameters.Heading != null && string.IsNullOrWhiteSpace(parameters.Heading))
        {
            result.AddErrorMessage("Upsell heading is required.");
            return result;
        }

        if (parameters.MaxProducts.HasValue && parameters.MaxProducts.Value <= 0)
        {
            result.AddErrorMessage("Max products must be greater than 0.");
            return result;
        }

        var effectiveStartsAt = parameters.StartsAt ?? rule.StartsAt;
        var effectiveEndsAt = parameters.ClearEndsAt
            ? null
            : parameters.EndsAt ?? rule.EndsAt;
        if (effectiveEndsAt.HasValue && effectiveEndsAt.Value <= effectiveStartsAt)
        {
            result.AddErrorMessage("End date must be after start date.");
            return result;
        }

        var effectiveCheckoutMode = parameters.CheckoutMode ?? rule.CheckoutMode;
        var effectiveDisplayLocation = parameters.DisplayLocation ?? rule.DisplayLocation;
        if (effectiveCheckoutMode == CheckoutUpsellMode.PostPurchase &&
            !effectiveDisplayLocation.HasFlag(UpsellDisplayLocation.Confirmation))
        {
            result.AddErrorMessage("Post-purchase upsells must include the Confirmation display location.");
            return result;
        }

        var ruleValidationError = ValidateRules(parameters.TriggerRules, parameters.RecommendationRules, parameters.EligibilityRules);
        if (ruleValidationError != null)
        {
            result.AddErrorMessage(ruleValidationError);
            return result;
        }

        // Apply updates BEFORE publishing cancelable UpsellRuleSavingNotification so handlers inspect proposed state
        if (parameters.Name != null) rule.Name = parameters.Name.Trim();
        if (parameters.Description != null) rule.Description = string.IsNullOrWhiteSpace(parameters.Description) ? null : parameters.Description.Trim();
        if (parameters.Heading != null) rule.Heading = parameters.Heading.Trim();
        if (parameters.Message != null) rule.Message = string.IsNullOrWhiteSpace(parameters.Message) ? null : parameters.Message.Trim();
        if (parameters.Priority.HasValue) rule.Priority = parameters.Priority.Value;
        if (parameters.MaxProducts.HasValue) rule.MaxProducts = parameters.MaxProducts.Value;
        if (parameters.SortBy.HasValue) rule.SortBy = parameters.SortBy.Value;
        if (parameters.SuppressIfInCart.HasValue) rule.SuppressIfInCart = parameters.SuppressIfInCart.Value;
        if (parameters.DisplayLocation.HasValue) rule.DisplayLocation = parameters.DisplayLocation.Value;
        if (parameters.CheckoutMode.HasValue) rule.CheckoutMode = parameters.CheckoutMode.Value;
        if (parameters.DefaultChecked.HasValue) rule.DefaultChecked = parameters.DefaultChecked.Value;
        if (parameters.AutoAddToBasket.HasValue) rule.AutoAddToBasket = parameters.AutoAddToBasket.Value;
        if (parameters.StartsAt.HasValue) rule.StartsAt = parameters.StartsAt.Value;
        if (parameters.EndsAt.HasValue) rule.EndsAt = parameters.EndsAt.Value;
        if (parameters.ClearEndsAt) rule.EndsAt = null;
        if (parameters.Timezone != null) rule.Timezone = string.IsNullOrWhiteSpace(parameters.Timezone) ? null : parameters.Timezone.Trim();
        if (parameters.DisplayStyles != null)
            rule.SetDisplayStyles(UpsellDisplayStylesSanitizer.Sanitize(parameters.DisplayStyles));
        if (parameters.ClearDisplayStyles)
            rule.SetDisplayStyles(null);

        if (parameters.TriggerRules != null)
        {
            var triggerRules = parameters.TriggerRules
                .Select(upsellFactory.CreateTriggerRule)
                .ToList();
            rule.SetTriggerRules(triggerRules);
        }

        if (parameters.RecommendationRules != null)
        {
            var recommendationRules = parameters.RecommendationRules
                .Select(upsellFactory.CreateRecommendationRule)
                .ToList();
            rule.SetRecommendationRules(recommendationRules);
        }

        if (parameters.EligibilityRules != null)
        {
            var eligibilityRules = parameters.EligibilityRules
                .Select(upsellFactory.CreateEligibilityRule)
                .ToList();
            rule.SetEligibilityRules(eligibilityRules);
        }

        // Recalculate status when schedule changes on a live/scheduled/expired rule (never auto-activate Draft or Disabled)
        var previousStatus = rule.Status;
        var scheduleChanged = parameters.StartsAt.HasValue || parameters.EndsAt.HasValue || parameters.ClearEndsAt;
        if (scheduleChanged && rule.Status is UpsellStatus.Active or UpsellStatus.Scheduled or UpsellStatus.Expired)
        {
            var now = DateTime.UtcNow;
            rule.Status = rule.EndsAt.HasValue && rule.EndsAt.Value <= now
                ? UpsellStatus.Expired
                : rule.StartsAt > now
                    ? UpsellStatus.Scheduled
                    : UpsellStatus.Active;
        }

        // Publish cancelable notification with proposed mutations applied (not persisted unless allowed)
        var savingNotification = new UpsellRuleSavingNotification(rule);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, ct))
        {
            result.AddErrorMessage(savingNotification.CancelReason ?? "Upsell rule update cancelled.");
            return result;
        }

        rule.DateUpdated = DateTime.UtcNow;

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.UpsellRules.Update(rule);
                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }

        await InvalidateCacheAsync(ct);

        await notificationPublisher.PublishAsync(new UpsellRuleSavedNotification(rule), ct);
        if (rule.Status != previousStatus)
        {
            await notificationPublisher.PublishAsync(
                new UpsellRuleStatusChangedNotification(rule, previousStatus, rule.Status), ct);
        }

        result.ResultObject = rule;
        result.AddSuccessMessage($"Upsell rule '{rule.Name}' updated successfully.");
        logger.LogInformation("Updated upsell rule {UpsellRuleId} - {UpsellRuleName}", rule.Id, rule.Name);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteAsync(Guid upsellRuleId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        UpsellRule? rule;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            rule = await readScope.ExecuteWithContextAsync(async db =>
                await db.UpsellRules
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == upsellRuleId, ct));
            readScope.Complete();
        }

        if (rule == null)
        {
            result.AddErrorMessage("Upsell rule not found.");
            return result;
        }

        var deletingNotification = new UpsellRuleDeletingNotification(rule);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, ct))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Upsell rule deletion cancelled.");
            return result;
        }

        bool deleted;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            deleted = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var tracked = await db.UpsellRules.FirstOrDefaultAsync(r => r.Id == upsellRuleId, ct);
                if (tracked == null)
                {
                    return false;
                }

                db.UpsellRules.Remove(tracked);
                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }

        if (!deleted)
        {
            result.AddErrorMessage("Upsell rule not found.");
            return result;
        }

        await InvalidateCacheAsync(ct);

        await notificationPublisher.PublishAsync(new UpsellRuleDeletedNotification(rule), ct);

        result.ResultObject = true;
        result.AddSuccessMessage($"Upsell rule '{rule.Name}' deleted successfully.");
        logger.LogInformation("Deleted upsell rule {UpsellRuleId} - {UpsellRuleName}", rule.Id, rule.Name);

        return result;
    }

    #endregion

    #region Status Management

    /// <inheritdoc />
    public async Task<CrudResult<UpsellRule>> ActivateAsync(Guid upsellRuleId, CancellationToken ct = default)
    {
        return await UpdateStatusAsync(
            upsellRuleId,
            (rule, now) => rule.EndsAt.HasValue && rule.EndsAt.Value <= now
                ? UpsellStatus.Expired
                : rule.StartsAt > now
                    ? UpsellStatus.Scheduled
                    : UpsellStatus.Active,
            rule => rule.Status == UpsellStatus.Expired
                ? $"Upsell rule '{rule.Name}' has already expired."
                : $"Upsell rule '{rule.Name}' activated.",
            (rule, previousStatus, newStatus) =>
                logger.LogInformation("Activated upsell rule {UpsellRuleId} from {OldStatus} to {NewStatus}",
                    rule.Id, previousStatus, newStatus),
            ct);
    }

    /// <inheritdoc />
    public async Task<CrudResult<UpsellRule>> DeactivateAsync(Guid upsellRuleId, CancellationToken ct = default)
    {
        return await UpdateStatusAsync(
            upsellRuleId,
            (_, _) => UpsellStatus.Disabled,
            rule => $"Upsell rule '{rule.Name}' deactivated.",
            (rule, _, _) => logger.LogInformation("Deactivated upsell rule {UpsellRuleId}", rule.Id),
            ct);
    }

    /// <inheritdoc />
    public async Task UpdateExpiredUpsellsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var transitions = await ExecuteWithSqliteLockRetryAsync(async () =>
        {
            var attemptTransitions = new List<(UpsellRule Rule, UpsellStatus OldStatus, UpsellStatus NewStatus)>();
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                // Transition Scheduled -> Active when StartsAt is reached
                var scheduledToActivate = await db.UpsellRules
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.Status == UpsellStatus.Scheduled && r.StartsAt <= now)
                    .ToListAsync(ct);

                foreach (var rule in scheduledToActivate)
                {
                    var oldStatus = rule.Status;
                    var nextStatus = rule.EndsAt.HasValue && rule.EndsAt.Value <= now
                        ? UpsellStatus.Expired
                        : UpsellStatus.Active;
                    rule.Status = nextStatus;
                    rule.DateUpdated = now;
                    attemptTransitions.Add((rule, oldStatus, nextStatus));
                    logger.LogInformation(
                        "Upsell rule {UpsellRuleId} transitioned from Scheduled to {NewStatus}",
                        rule.Id,
                        nextStatus);
                }

                // Transition Active -> Expired when EndsAt is passed
                var activeToExpire = await db.UpsellRules
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.Status == UpsellStatus.Active && r.EndsAt.HasValue && r.EndsAt <= now)
                    .ToListAsync(ct);

                foreach (var rule in activeToExpire)
                {
                    var oldStatus = rule.Status;
                    rule.Status = UpsellStatus.Expired;
                    rule.DateUpdated = now;
                    attemptTransitions.Add((rule, oldStatus, UpsellStatus.Expired));
                    logger.LogInformation("Upsell rule {UpsellRuleId} transitioned from Active to Expired", rule.Id);
                }

                if (scheduledToActivate.Count > 0 || activeToExpire.Count > 0)
                {
                    await db.SaveChangesAsync(ct);
                }

                return true;
            });

            scope.Complete();
            return attemptTransitions;
        }, ct);

        if (transitions.Count > 0)
        {
            await InvalidateCacheAsync(ct);

            foreach (var (rule, oldStatus, newStatus) in transitions)
            {
                await notificationPublisher.PublishAsync(
                    new UpsellRuleStatusChangedNotification(rule, oldStatus, newStatus),
                    ct);
            }
        }
    }

    #endregion

    #region Bulk Operations

    /// <inheritdoc />
    public async Task<List<UpsellRule>> GetActiveUpsellRulesAsync(CancellationToken ct = default)
    {
        var filter = storeContext?.GetScopeFilter();
        if (filter is { IsAllStores: true, IsUnrestrictedAllStores: false })
        {
            return await LoadActiveUpsellRulesFromDatabaseAsync(ct);
        }

        string scopedKey;
        string[] tags;
        if (filter is { IsUnrestrictedAllStores: true })
        {
            scopedKey = $"{CacheKey}:all-stores";
            tags = [CacheTag];
        }
        else
        {
            var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
            scopedKey = storeId == Guid.Empty
                ? CacheKey
                : StoreCacheKeyHelper.BuildKey(storeId, "upsells", "active");
            tags = storeId == Guid.Empty
                ? [CacheTag]
                : [CacheTag, StoreCacheKeyHelper.BuildStoreTag(storeId)];
        }

        if (cacheService != null)
        {
            return await cacheService.GetOrCreateAsync(
                scopedKey,
                LoadActiveUpsellRulesFromDatabaseAsync,
                TimeSpan.FromSeconds(_settings.CacheDurationSeconds),
                tags,
                ct) ?? [];
        }

        if (cache.TryGetValue(scopedKey, out List<UpsellRule>? cached) && cached != null)
            return cached;

        var rules = await LoadActiveUpsellRulesFromDatabaseAsync(ct);
        cache.Set(scopedKey, rules, TimeSpan.FromSeconds(_settings.CacheDurationSeconds));
        return rules;
    }

    private async Task<List<UpsellRule>> LoadActiveUpsellRulesFromDatabaseAsync(CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var rules = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.UpsellRules
                .AsNoTracking()
                .ApplyStoreScope(storeContext, r => r.StoreId)
                .Where(r => r.Status == UpsellStatus.Active);

            return await query
                .OrderBy(r => r.Priority)
                .ThenBy(r => r.DateCreated)
                .ThenBy(r => r.Id)
                .ToListAsync(ct);
        });
        scope.Complete();
        return rules;
    }

    /// <inheritdoc />
    public async Task<List<UpsellRule>> GetActiveUpsellRulesForLocationAsync(UpsellDisplayLocation location, CancellationToken ct = default)
    {
        var activeRules = await GetActiveUpsellRulesAsync(ct);
        return activeRules
            .Where(r => (r.DisplayLocation & location) != 0)
            .ToList();
    }

    private async Task<CrudResult<UpsellRule>> UpdateStatusAsync(
        Guid upsellRuleId,
        Func<UpsellRule, DateTime, UpsellStatus> resolveStatus,
        Func<UpsellRule, string> successMessageFactory,
        Action<UpsellRule, UpsellStatus, UpsellStatus> logAction,
        CancellationToken ct)
    {
        var result = new CrudResult<UpsellRule>();

        UpsellRule? rule;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            rule = await readScope.ExecuteWithContextAsync(async db =>
                await db.UpsellRules
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .FirstOrDefaultAsync(r => r.Id == upsellRuleId, ct));
            readScope.Complete();
        }

        if (rule == null)
        {
            result.AddErrorMessage("Upsell rule not found.");
            return result;
        }

        var now = DateTime.UtcNow;
        var newStatus = resolveStatus(rule, now);

        var statusChangingNotification = new UpsellRuleStatusChangingNotification(rule, rule.Status, newStatus);
        if (await notificationPublisher.PublishCancelableAsync(statusChangingNotification, ct))
        {
            result.AddErrorMessage(statusChangingNotification.CancelReason ?? "Status change cancelled.");
            return result;
        }

        var previousStatus = rule.Status;
        UpsellRule? updatedRule;
        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            updatedRule = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var tracked = await db.UpsellRules.FirstOrDefaultAsync(r => r.Id == upsellRuleId, ct);
                if (tracked == null)
                {
                    return null;
                }

                tracked.Status = newStatus;
                tracked.DateUpdated = now;
                await db.SaveChangesAsync(ct);
                return tracked;
            });
            writeScope.Complete();
        }

        if (updatedRule == null)
        {
            result.AddErrorMessage("Upsell rule not found.");
            return result;
        }

        rule = updatedRule;

        await InvalidateCacheAsync(ct);

        await notificationPublisher.PublishAsync(
            new UpsellRuleStatusChangedNotification(rule, previousStatus, newStatus), ct);

        result.ResultObject = rule;
        result.AddSuccessMessage(successMessageFactory(rule));
        logAction(rule, previousStatus, newStatus);

        return result;
    }

    #endregion

    #region Private Helpers

    private static string? ValidateRules(
        List<CreateUpsellTriggerRuleParameters>? triggerRules,
        List<CreateUpsellRecommendationRuleParameters>? recommendationRules,
        List<CreateUpsellEligibilityRuleParameters>? eligibilityRules)
    {
        if (triggerRules != null)
        {
            foreach (var trigger in triggerRules)
            {
                switch (trigger.TriggerType)
                {
                    case UpsellTriggerType.MinimumCartValue:
                    case UpsellTriggerType.MaximumCartValue:
                        if (!trigger.Value.HasValue || trigger.Value.Value < 0m)
                            return "Cart value triggers require a non-negative amount.";
                        break;
                    case UpsellTriggerType.CartValueBetween:
                        if (!trigger.Min.HasValue || !trigger.Max.HasValue || trigger.Min.Value < 0m || trigger.Max.Value < 0m)
                            return "Cart value range triggers require non-negative minimum and maximum amounts.";
                        if (trigger.Min.Value > trigger.Max.Value)
                            return "Cart value trigger minimum must be less than or equal to maximum.";
                        break;
                    default:
                        if (trigger.TriggerIds == null || trigger.TriggerIds.Count == 0)
                            return $"Trigger rule of type '{trigger.TriggerType}' requires at least one target.";
                        break;
                }
            }
        }

        if (recommendationRules != null)
        {
            foreach (var rec in recommendationRules)
            {
                if (rec.RecommendationIds == null || rec.RecommendationIds.Count == 0)
                    return $"Recommendation rule of type '{rec.RecommendationType}' requires at least one target.";
            }
        }

        if (eligibilityRules != null)
        {
            foreach (var eligibility in eligibilityRules)
            {
                if (eligibility.EligibilityType != UpsellEligibilityType.AllCustomers &&
                    (eligibility.EligibilityIds == null || eligibility.EligibilityIds.Count == 0))
                {
                    return $"Eligibility rule of type '{eligibility.EligibilityType}' requires at least one target.";
                }
            }
        }

        return null;
    }

    private async Task<T> ExecuteWithSqliteLockRetryAsync<T>(
        Func<Task<T>> operation,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                return await operation();
            }
            catch (Exception ex) when (IsTransientSqliteLockException(ex) && attempt < SqliteLockRetryAttempts)
            {
                var delay = GetSqliteLockRetryDelay(attempt);
                logger.LogWarning(
                    ex,
                    "SQLite lock contention during upsell status updates (attempt {Attempt}/{MaxAttempts}). Retrying in {DelayMs}ms.",
                    attempt,
                    SqliteLockRetryAttempts,
                    (int)delay.TotalMilliseconds);
                await Task.Delay(delay, ct);
            }
        }
    }

    private static bool IsTransientSqliteLockException(Exception exception)
    {
        if (exception is DbUpdateException dbUpdateException &&
            dbUpdateException.InnerException is SqliteException dbUpdateSqliteException)
        {
            return dbUpdateSqliteException.SqliteErrorCode is 5 or 6 ||
                   dbUpdateSqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   dbUpdateSqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        if (exception is SqliteException sqliteException)
        {
            return sqliteException.SqliteErrorCode is 5 or 6 ||
                   sqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   sqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        return exception.InnerException is not null && IsTransientSqliteLockException(exception.InnerException);
    }

    private static TimeSpan GetSqliteLockRetryDelay(int attempt)
        => TimeSpan.FromMilliseconds(Math.Min(1200, 200 * attempt));

    private async Task InvalidateCacheAsync(CancellationToken ct)
    {
        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(CacheTag, ct);
        }

        cache.Remove(CacheKey);
        cache.Remove($"{CacheKey}:all-stores");
        var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
        if (storeId != Guid.Empty)
        {
            cache.Remove(StoreCacheKeyHelper.BuildKey(storeId, "upsells", "active"));
        }
    }

    #endregion
}
