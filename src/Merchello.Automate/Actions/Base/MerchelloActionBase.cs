using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Merchello.Automate.Configuration;
using Merchello.Automate.Execution;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.StepTypes;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Automate.Actions.Base;

/// <summary>
/// Base class for Merchello Umbraco Automate actions.
/// Resolves scoped Merchello services via <see cref="IServiceScopeFactory"/> per execution and
/// standardizes validation, logging, and <see cref="CrudResult{T}"/> error mapping.
/// </summary>
public abstract class MerchelloActionBase<TSettings, TOutput>(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : ActionBase<TSettings, TOutput>(infrastructure), IAction
    where TSettings : class, new()
    where TOutput : class
{
    protected IServiceScopeFactory ServiceScopeFactory { get; } = serviceScopeFactory;

    /// <summary>
    /// Reads the stored settings, and refuses a reference to an empty configuration value: only a setting that the
    /// merchant left blank means "everything". <see cref="EditableModelFieldAttribute.BindingMustResolve"/> asks the same
    /// of a <c>${...}</c> binding. A text setting that may be empty does not have it.
    /// </summary>
    object? IStepType.ResolveSettings(Dictionary<string, object?> settings)
    {
        var resolved = ResolveSettings(settings);
        if (resolved is null)
        {
            return null;
        }

        foreach (var (setting, stored) in EmptySettingReferences.Find(resolved, settings))
        {
            var field = setting.GetCustomAttribute<EditableModelFieldAttribute>();
            if (field is not { SupportsBindings: true, BindingMustResolve: false })
            {
                throw new SettingsResolutionException(
                    $"'{field?.Label ?? setting.Name}' refers to '{stored.Trim()}', which is empty. Fill in that value, or leave the setting blank.");
            }
        }

        return resolved;
    }

    protected static bool TryParseRequiredGuid(
        string? rawValue,
        string fieldName,
        out Guid parsed,
        out ActionResult? failure)
    {
        if (Guid.TryParse(rawValue?.Trim(), out parsed) && parsed != Guid.Empty)
        {
            failure = null;
            return true;
        }

        parsed = Guid.Empty;
        failure = FailValidation($"{fieldName} must be a valid non-empty GUID.");
        return false;
    }

    protected static bool TryParseOptionalGuid(
        string? rawValue,
        string fieldName,
        out Guid? parsed,
        out ActionResult? failure)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            parsed = null;
            failure = null;
            return true;
        }

        if (Guid.TryParse(rawValue.Trim(), out var value) && value != Guid.Empty)
        {
            parsed = value;
            failure = null;
            return true;
        }

        parsed = null;
        failure = FailValidation($"{fieldName} must be empty or a valid GUID.");
        return false;
    }

    /// <summary>
    /// Reads a number from a text setting, after Umbraco Automate has resolved its bindings. The decimal separator
    /// is a point. A thousands separator is refused, because "1,50" would otherwise be read as 150.
    /// </summary>
    protected static bool TryParseOptionalDecimal(
        string? rawValue,
        string fieldName,
        out decimal? parsed,
        out ActionResult? failure)
    {
        parsed = null;
        failure = null;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return true;
        }

        if (decimal.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            parsed = value;
            return true;
        }

        failure = FailValidation($"{fieldName} must be a number such as 12.50, but was '{rawValue.Trim()}'.");
        return false;
    }

    /// <summary>
    /// Reads an amount of money where only a setting without a value means everything. An empty text is refused:
    /// version 2.14.2 failed on it too, and the Automate screen saves no value for a field that is cleared.
    /// </summary>
    protected static bool TryParseAmountOrEverything(
        string? rawValue,
        string fieldName,
        out decimal? parsed,
        out ActionResult? failure)
    {
        if (rawValue is null || !string.IsNullOrWhiteSpace(rawValue))
        {
            return TryParseOptionalDecimal(rawValue, fieldName, out parsed, out failure);
        }

        parsed = null;
        failure = FailValidation(
            $"{fieldName} is stored as an empty text, which does not say how much. Enter an amount in Umbraco Automate and save it. For the full amount, enter a number, delete it again and save.");
        return false;
    }

    protected static bool TryParseOptionalInt(
        string? rawValue,
        string fieldName,
        out int? parsed,
        out ActionResult? failure)
    {
        parsed = null;
        if (!TryParseOptionalDecimal(rawValue, fieldName, out var number, out failure))
        {
            return false;
        }

        if (number is null)
        {
            return true;
        }

        if (number != decimal.Truncate(number.Value) || number is < int.MinValue or > int.MaxValue)
        {
            failure = FailValidation($"{fieldName} must be a whole number, but was '{rawValue!.Trim()}'.");
            return false;
        }

        parsed = (int)number.Value;
        return true;
    }

    /// <summary>
    /// Reads an optional value by the names of <typeparamref name="TEnum"/>. Numbers are refused, because they can stand
    /// for a value that does not exist.
    /// </summary>
    protected static bool TryParseOptionalEnum<TEnum>(
        string? rawValue,
        string fieldName,
        out TEnum? parsed,
        out ActionResult? errorResult)
        where TEnum : struct, Enum
    {
        parsed = null;
        errorResult = null;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return true;
        }

        var names = Enum.GetNames<TEnum>();
        if (names.FirstOrDefault(n => n.Equals(rawValue.Trim(), StringComparison.OrdinalIgnoreCase)) is not { } name)
        {
            errorResult = FailValidation($"{fieldName} '{rawValue}' is not valid. Use one of: {string.Join(", ", names)}.");
            return false;
        }

        parsed = Enum.Parse<TEnum>(name);
        return true;
    }

    /// <summary>
    /// Whether the merchant picked <paramref name="other"/> instead of the default. Fails for any other value, because the
    /// default would then do something that nobody asked for. Blank stands for the default.
    /// </summary>
    protected static bool TryParseChoice(
        string? rawValue,
        string fieldName,
        string defaultValue,
        string other,
        out bool isOther,
        out ActionResult? failure)
    {
        var value = rawValue?.Trim();
        isOther = string.Equals(value, other, StringComparison.OrdinalIgnoreCase);
        failure = isOther || string.IsNullOrEmpty(value) || value.Equals(defaultValue, StringComparison.OrdinalIgnoreCase)
            ? null
            : FailValidation($"{fieldName} '{value}' is not valid. Use one of: {defaultValue}, {other}.");
        return failure is null;
    }

    protected static bool TryParseTriStateBool(string? rawValue, out bool? parsed)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            parsed = null;
            return true;
        }

        if (bool.TryParse(rawValue.Trim(), out var value))
        {
            parsed = value;
            return true;
        }

        parsed = null;
        return false;
    }

    protected static ActionResult FailValidation(string message) =>
        ActionResult.Failed(new ArgumentException(message), StepRunErrorCategory.Validation);

    protected static ActionResult FailAuth(string message) =>
        ActionResult.Failed(new UnauthorizedAccessException(message), StepRunErrorCategory.Authentication);

    protected static ActionResult FailOperation(string message, StepRunErrorCategory category = StepRunErrorCategory.Unknown) =>
        ActionResult.Failed(new InvalidOperationException(message), category);

    protected static ActionResult FailFromCrudResult<T>(
        ActionContext context,
        CrudResult<T> result,
        string fallbackMessage)
    {
        var errorMessages = result.Messages
            .Where(m => m.ResultMessageType == ResultMessageType.Error && !string.IsNullOrWhiteSpace(m.Message))
            .Select(m => m.Message!)
            .ToList();

        var combined = errorMessages.Count > 0
            ? string.Join("; ", errorMessages)
            : fallbackMessage;

        context.LogError(combined);
        return ActionResult.Failed(new InvalidOperationException(combined), StepRunErrorCategory.Unknown);
    }

    /// <summary>
    /// Fails a step that may have moved money. Automate retries most failures; <see cref="StepRunErrorCategory.Validation"/>
    /// is one it does not retry, because a person has to check the payment gateway first.
    /// </summary>
    protected static ActionResult FailWithUnknownOutcome<T>(ActionContext context, CrudResult<T> result, string fallbackMessage)
    {
        var message = result.Messages.FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message ?? fallbackMessage;
        context.LogError($"{message} This step is not repeated automatically.");
        return FailOperation(message, StepRunErrorCategory.Validation);
    }

    /// <summary>
    /// Records what a service remarked on a success, for example that an earlier attempt had already done the work.
    /// </summary>
    protected static void LogWarnings<T>(ActionContext context, CrudResult<T> result)
    {
        foreach (var message in result.Messages.Where(m => m.ResultMessageType == ResultMessageType.Warning))
        {
            context.LogWarning(message.Message ?? string.Empty);
        }
    }

    protected static string FormatActorName(ActionContext context)
    {
        var automationName = context.ExecutionContext?.AutomationName;
        return !string.IsNullOrWhiteSpace(automationName)
            ? $"Automate: {automationName}"
            : "Umbraco Automate";
    }

    /// <summary>
    /// Returns the idempotency key for work that must happen once for each time an automation asks for it.
    /// A key that the merchant entered is used as it is. Otherwise the key names the run, the step and the loop
    /// round, so that every round does its own work and a retry of one round does not repeat it.
    /// </summary>
    protected static string ResolveIdempotencyKey(ActionContext context, string? merchantKey, string prefix) =>
        string.IsNullOrWhiteSpace(merchantKey)
            ? $"{prefix}-{context.RunId:N}-{context.StepId:N}{AutomationLoopRound.Resolve(context)}"
            : merchantKey.Trim();

    /// <summary>
    /// Returns the key that version 2.14.2 and earlier used for this step, when it can only stand for the current round
    /// and differs from <see cref="ResolveIdempotencyKey"/>; otherwise null. Those versions used one key for all rounds.
    /// </summary>
    private protected static string? ResolveKeyOfEarlierVersions(ActionContext context, string? merchantKey, string prefix) =>
        string.IsNullOrWhiteSpace(merchantKey) &&
        AutomationLoopRound.IsOnlyVisit() &&
        AutomationLoopRound.Resolve(context).Length > 0
            ? $"{prefix}-{context.RunId:N}-{context.StepId:N}"
            : null;

    /// <summary>
    /// Returns the ID for a record that an automation creates, made from the same run, step and round as
    /// <see cref="ResolveIdempotencyKey"/>. When the site stopped after the record was saved, the retry asks for the
    /// same ID, and the database cannot hold it twice.
    /// </summary>
    protected static Guid ResolveRecordId(ActionContext context, string prefix) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(ResolveIdempotencyKey(context, merchantKey: null, prefix))).AsSpan(0, 16));

    protected static Guid? GetActorUserId(ActionContext context)
    {
        var key = context.ExecutionContext?.ServiceAccountKey ?? Guid.Empty;
        return key != Guid.Empty ? key : null;
    }

    /// <summary>
    /// Runs an Automate action callback inside an explicit <see cref="IStoreContext"/> scope when an
    /// optional StoreId or StoreKey is provided (or binds the default store when ambient scope is empty),
    /// enforcing Workspace Service Account store RBAC when <paramref name="actionContext"/> is supplied.
    /// </summary>
    protected static async Task<ActionResult> RunInOptionalStoreScopeAsync(
        IServiceProvider scopedServices,
        string? storeIdOrKey,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        ActionContext? actionContext = null,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();

        if (string.IsNullOrWhiteSpace(storeIdOrKey))
        {
            if (storeContext is not null &&
                storeContext.CurrentStoreId != Guid.Empty &&
                !storeContext.IsAllStoresScope)
            {
                if (multiStoreService is not null)
                {
                    var activeStore = await multiStoreService.GetStoreByIdAsync(storeContext.CurrentStoreId, cancellationToken);
                    if (activeStore is null || !activeStore.IsActive)
                    {
                        return FailValidation($"Store '{storeContext.CurrentStoreId}' was not found or is not active.");
                    }
                }

                if (actionContext is not null)
                {
                    var activeAuthFailure = await AuthorizeStoreForContextAsync(
                        scopedServices,
                        actionContext,
                        storeContext.CurrentStoreId,
                        cancellationToken,
                        explicitAuthorizer);
                    if (activeAuthFailure is not null)
                    {
                        return activeAuthFailure;
                    }
                }

                return await callback();
            }

            if (multiStoreService is not null)
            {
                var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
                if (defaultStore is not null)
                {
                    if (!defaultStore.IsActive)
                    {
                        return FailValidation($"Store '{defaultStore.DisplayName}' is not active.");
                    }

                    if (actionContext is not null)
                    {
                        var defaultAuthFailure = await AuthorizeStoreForContextAsync(
                            scopedServices,
                            actionContext,
                            defaultStore.Id,
                            cancellationToken,
                            explicitAuthorizer);
                        if (defaultAuthFailure is not null)
                        {
                            return defaultAuthFailure;
                        }
                    }

                    if (storeContext is not null)
                    {
                        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, defaultStore.IsDefault))
                        {
                            return await callback();
                        }
                    }
                }
            }

            return await callback();
        }

        if (storeContext is null || multiStoreService is null)
        {
            return await callback();
        }

        var trimmed = storeIdOrKey.Trim();
        var store = Guid.TryParse(trimmed, out var parsedId)
            ? await multiStoreService.GetStoreByIdAsync(parsedId, cancellationToken)
            : await multiStoreService.GetStoreByKeyAsync(trimmed, cancellationToken);

        if (store is null || !store.IsActive)
        {
            return FailValidation($"Store '{trimmed}' was not found or is not active.");
        }

        if (actionContext is not null)
        {
            var storeAuthFailure = await AuthorizeStoreForContextAsync(
                scopedServices,
                actionContext,
                store.Id,
                cancellationToken,
                explicitAuthorizer);
            if (storeAuthFailure is not null)
            {
                return storeAuthFailure;
            }
        }

        using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
        {
            return await callback();
        }
    }

    /// <summary>
    /// Runs an Automate action callback inside the resolved entity store's <see cref="IStoreContext"/> scope
    /// (or the default store when <paramref name="entityStoreId"/> is null/empty), enforcing Service Account store RBAC.
    /// </summary>
    protected static async Task<ActionResult> RunInEntityStoreScopeAsync(
        IServiceProvider scopedServices,
        ActionContext? actionContext,
        Guid? entityStoreId,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();

        Guid? targetStoreId = entityStoreId.HasValue && entityStoreId.Value != Guid.Empty
            ? entityStoreId.Value
            : null;

        if (!targetStoreId.HasValue && multiStoreService is not null)
        {
            var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
            if (defaultStore is null)
            {
                return FailAuth("Unable to resolve default Merchello store for entity scope.");
            }

            if (!defaultStore.IsActive)
            {
                return FailValidation($"Store '{defaultStore.DisplayName}' is not active.");
            }

            targetStoreId = defaultStore.Id;
        }
        else if (targetStoreId.HasValue && multiStoreService is not null)
        {
            var targetStore = await multiStoreService.GetStoreByIdAsync(targetStoreId.Value, cancellationToken);
            if (targetStore is null || !targetStore.IsActive)
            {
                return FailValidation($"Store '{targetStoreId.Value}' was not found or is not active.");
            }
        }

        if (actionContext is not null && targetStoreId.HasValue)
        {
            var storeAuthFailure = await AuthorizeStoreForContextAsync(
                scopedServices,
                actionContext,
                targetStoreId.Value,
                cancellationToken,
                explicitAuthorizer);
            if (storeAuthFailure is not null)
            {
                return storeAuthFailure;
            }
        }

        if (storeContext is null)
        {
            return await callback();
        }

        if (multiStoreService is null)
        {
            if (!targetStoreId.HasValue && !storeContext.IsDefaultStore)
            {
                using (storeContext.BeginScope(Guid.Empty, Merchello.Core.Settings.Services.StoreContext.DefaultStoreKey, isDefaultStore: true))
                {
                    return await callback();
                }
            }

            return await callback();
        }

        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            targetStoreId,
            multiStoreService,
            cancellationToken);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
        return await callback();
    }

    protected static async Task<ActionResult> RunInInvoiceStoreScopeAsync(
        IServiceProvider scopedServices,
        ActionContext actionContext,
        Guid invoiceId,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var storeId = await ResolveInvoiceStoreIdAsync(scopedServices, invoiceId, explicitAuthorizer, cancellationToken);
        return await RunInEntityStoreScopeAsync(scopedServices, actionContext, storeId, callback, cancellationToken, explicitAuthorizer);
    }

    protected static async Task<ActionResult> RunInOrderStoreScopeAsync(
        IServiceProvider scopedServices,
        ActionContext actionContext,
        Guid orderId,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var storeId = await ResolveOrderStoreIdAsync(scopedServices, orderId, explicitAuthorizer, cancellationToken);
        return await RunInEntityStoreScopeAsync(scopedServices, actionContext, storeId, callback, cancellationToken, explicitAuthorizer);
    }

    protected static async Task<ActionResult> RunInDraftOrderStoreScopeAsync(
        IServiceProvider scopedServices,
        ActionContext actionContext,
        Guid draftOrderId,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var storeId = await ResolveDraftOrderStoreIdAsync(scopedServices, draftOrderId, explicitAuthorizer, cancellationToken);
        return await RunInEntityStoreScopeAsync(scopedServices, actionContext, storeId, callback, cancellationToken, explicitAuthorizer);
    }

    protected static async Task<ActionResult> RunInShipmentStoreScopeAsync(
        IServiceProvider scopedServices,
        ActionContext actionContext,
        Guid shipmentId,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var storeId = await ResolveShipmentStoreIdAsync(scopedServices, shipmentId, explicitAuthorizer, cancellationToken);
        return await RunInEntityStoreScopeAsync(scopedServices, actionContext, storeId, callback, cancellationToken, explicitAuthorizer);
    }

    protected static async Task<ActionResult> RunInProductFeedStoreScopeAsync(
        IServiceProvider scopedServices,
        ActionContext actionContext,
        Guid feedId,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var storeId = await ResolveProductFeedStoreIdAsync(scopedServices, feedId, explicitAuthorizer, cancellationToken);
        return await RunInEntityStoreScopeAsync(scopedServices, actionContext, storeId, callback, cancellationToken, explicitAuthorizer);
    }

    protected static async Task<ActionResult> RunInSubscriptionStoreScopeAsync(
        IServiceProvider scopedServices,
        ActionContext actionContext,
        Guid subscriptionId,
        string? explicitStoreIdOrKey,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitStoreIdOrKey))
        {
            return await RunInOptionalStoreScopeAsync(
                scopedServices,
                explicitStoreIdOrKey,
                callback,
                cancellationToken,
                actionContext,
                explicitAuthorizer);
        }

        var storeId = await ResolveSubscriptionStoreIdAsync(scopedServices, subscriptionId, explicitAuthorizer, cancellationToken);
        return await RunInEntityStoreScopeAsync(scopedServices, actionContext, storeId, callback, cancellationToken, explicitAuthorizer);
    }

    protected static async Task<ActionResult?> ValidateStoreWarehouseAndProductAccessAsync(
        IServiceProvider scopedServices,
        Guid? warehouseId,
        Guid? productRootId,
        Guid? productId,
        CancellationToken cancellationToken)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
        if (storeContext is null ||
            multiStoreService is null ||
            storeContext.IsAllStoresScope ||
            storeContext.CurrentStoreId == Guid.Empty)
        {
            return null;
        }

        var storeId = storeContext.CurrentStoreId;

        if (warehouseId.HasValue)
        {
            var allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(storeId, cancellationToken);
            if (allowedWarehouseIds is not null && !allowedWarehouseIds.Contains(warehouseId.Value))
            {
                return FailAuth($"Warehouse '{warehouseId.Value}' is not assigned to the active store.");
            }
        }

        if (productRootId.HasValue || productId.HasValue)
        {
            var allowedProductRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeId, cancellationToken);
            if (allowedProductRootIds is not null)
            {
                if (productRootId.HasValue && !allowedProductRootIds.Contains(productRootId.Value))
                {
                    return FailAuth($"Product root '{productRootId.Value}' is not assigned to the active store.");
                }

                if (productId.HasValue)
                {
                    var efScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
                    if (efScopeProvider is not null)
                    {
                        Guid? owningRootId;
                        using (var efScope = efScopeProvider.CreateScope())
                        {
                            owningRootId = await efScope.ExecuteWithContextAsync(async db =>
                                await db.Products
                                    .AsNoTracking()
                                    .Where(p => p.Id == productId.Value)
                                    .Select(p => (Guid?)p.ProductRootId)
                                    .FirstOrDefaultAsync(cancellationToken));
                            efScope.Complete();
                        }

                        if (owningRootId.HasValue && !allowedProductRootIds.Contains(owningRootId.Value))
                        {
                            return FailAuth($"Product '{productId.Value}' is not assigned to the active store.");
                        }
                    }
                }
            }
        }

        return null;
    }

    protected static async Task<List<WarehouseInventoryItem>> GetScopedLowStockProductsAsync(
        IServiceProvider scopedServices,
        IWarehouseService warehouseService,
        Guid? requestedWarehouseId,
        CancellationToken cancellationToken)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();

        HashSet<Guid>? allowedWarehouseIds = null;
        HashSet<Guid>? allowedProductRootIds = null;
        if (storeContext is not null &&
            multiStoreService is not null &&
            !storeContext.IsAllStoresScope &&
            storeContext.CurrentStoreId != Guid.Empty)
        {
            allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, cancellationToken);
            allowedProductRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, cancellationToken);
        }

        List<WarehouseInventoryItem> items;
        if (allowedWarehouseIds is not null)
        {
            if (requestedWarehouseId.HasValue)
            {
                items = allowedWarehouseIds.Contains(requestedWarehouseId.Value)
                    ? await warehouseService.GetLowStockProducts(requestedWarehouseId.Value, cancellationToken)
                    : [];
            }
            else if (allowedWarehouseIds.Count == 0)
            {
                items = [];
            }
            else
            {
                items = [];
                foreach (var allowedWhId in allowedWarehouseIds)
                {
                    var warehouseItems = await warehouseService.GetLowStockProducts(allowedWhId, cancellationToken);
                    items.AddRange(warehouseItems);
                }
            }
        }
        else
        {
            items = await warehouseService.GetLowStockProducts(requestedWarehouseId, cancellationToken);
        }

        if (allowedProductRootIds is null || items.Count == 0)
        {
            return items;
        }

        if (allowedProductRootIds.Count == 0)
        {
            return [];
        }

        var efScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efScopeProvider is null)
        {
            return items;
        }

        var productIds = items.Select(i => i.ProductId).Distinct().ToList();
        var allowedProductIds = new HashSet<Guid>();
        using (var efScope = efScopeProvider.CreateScope())
        {
            await efScope.ExecuteWithContextAsync<bool>(async db =>
            {
                foreach (var chunk in productIds.Chunk(500))
                {
                    var chunkIds = chunk.ToList();
                    var matched = await db.Products
                        .AsNoTracking()
                        .Where(p => chunkIds.Contains(p.Id) && allowedProductRootIds.Contains(p.ProductRootId))
                        .Select(p => p.Id)
                        .ToListAsync(cancellationToken);
                    foreach (var id in matched)
                    {
                        allowedProductIds.Add(id);
                    }
                }

                return true;
            });
            efScope.Complete();
        }

        return items.Where(i => allowedProductIds.Contains(i.ProductId)).ToList();
    }

    protected static async Task<List<ProductStockLevel>> FilterWarehouseStockLevelsAsync(
        IServiceProvider scopedServices,
        List<ProductStockLevel> levels,
        CancellationToken cancellationToken)
    {
        if (levels.Count == 0)
        {
            return levels;
        }

        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
        if (storeContext is null ||
            multiStoreService is null ||
            storeContext.IsAllStoresScope ||
            storeContext.CurrentStoreId == Guid.Empty)
        {
            return levels;
        }

        var allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, cancellationToken);
        if (allowedWarehouseIds is null)
        {
            return levels;
        }

        return levels.Where(l => allowedWarehouseIds.Contains(l.WarehouseId)).ToList();
    }

    /// <summary>
    /// Enters an explicit <see cref="IStoreContext"/> scope when an Automate action specifies an optional StoreId or StoreKey.
    /// Prefer <see cref="RunInOptionalStoreScopeAsync"/> — calling <see cref="IStoreContext.BeginScope"/> inside an async method
    /// causes <see cref="AsyncLocal{T}"/> scope changes to revert on return.
    /// </summary>
    [Obsolete("Use RunInOptionalStoreScopeAsync instead. Calling BeginScope inside an async method causes AsyncLocal<T> store scope reversion across nested DI scopes.", error: false)]
    protected static async Task<(IDisposable? StoreScope, ActionResult? Failure)> EnterOptionalStoreScopeAsync(
        IServiceProvider scopedServices,
        string? storeIdOrKey,
        CancellationToken cancellationToken,
        ActionContext? actionContext = null)
    {
        if (string.IsNullOrWhiteSpace(storeIdOrKey))
        {
            return (null, null);
        }

        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
        if (storeContext is null || multiStoreService is null)
        {
            return (null, null);
        }

        var trimmed = storeIdOrKey.Trim();
        var store = Guid.TryParse(trimmed, out var parsedId)
            ? await multiStoreService.GetStoreByIdAsync(parsedId, cancellationToken)
            : await multiStoreService.GetStoreByKeyAsync(trimmed, cancellationToken);

        if (store is null)
        {
            return (null, FailValidation($"Store '{trimmed}' was not found."));
        }

        if (actionContext is not null)
        {
            var storeAuthFailure = await AuthorizeStoreForContextAsync(scopedServices, actionContext, store.Id, cancellationToken);
            if (storeAuthFailure is not null)
            {
                return (null, storeAuthFailure);
            }
        }

        return (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault), null);
    }

    /// <summary>
    /// Resolves the store owning a payment's invoice, verifies Workspace Service Account store RBAC,
    /// and runs <paramref name="callback"/> inside that store's <see cref="IStoreContext"/> scope so
    /// multi-store gateway secrets and store-currency refund caps execute against the exact store.
    /// </summary>
    protected static async Task<ActionResult> RunInPaymentStoreScopeAsync(
        IServiceProvider scopedServices,
        ActionContext actionContext,
        Guid paymentId,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var paymentService = scopedServices.GetService<IPaymentService>();
        var invoiceService = scopedServices.GetService<IInvoiceService>();
        var storeContext = scopedServices.GetService<IStoreContext>();

        Guid? targetStoreId = null;
        if (paymentService is not null)
        {
            using (storeContext?.BeginAllStoresScope())
            {
                var payment = await paymentService.GetPaymentAsync(paymentId, cancellationToken);
                if (payment is not null)
                {
                    var invoice = payment.Invoice ?? (invoiceService is not null
                        ? await invoiceService.GetInvoiceAsync(payment.InvoiceId, cancellationToken)
                        : null);
                    targetStoreId = invoice?.StoreId;
                }
            }
        }

        return await RunInEntityStoreScopeAsync(
            scopedServices,
            actionContext,
            targetStoreId,
            callback,
            cancellationToken,
            explicitAuthorizer);
    }

    private static bool NeedsStoreLookup(IServiceProvider scopedServices, IMerchelloAutomateAuthorizer? explicitAuthorizer) =>
        scopedServices.GetService<IStoreContext>() is not null ||
        scopedServices.GetService<IMerchelloMultiStoreService>() is not null ||
        explicitAuthorizer is not null ||
        scopedServices.GetService<IMerchelloAutomateAuthorizer>() is not null;

    private static async Task<Guid?> ResolveInvoiceStoreIdAsync(
        IServiceProvider scopedServices,
        Guid invoiceId,
        IMerchelloAutomateAuthorizer? explicitAuthorizer,
        CancellationToken cancellationToken)
    {
        if (!NeedsStoreLookup(scopedServices, explicitAuthorizer))
        {
            return null;
        }

        var efScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efScopeProvider is not null)
        {
            using var efScope = efScopeProvider.CreateScope();
            var storeId = await efScope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .Where(i => i.Id == invoiceId)
                    .Select(i => i.StoreId)
                    .FirstOrDefaultAsync(cancellationToken));
            efScope.Complete();
            return storeId;
        }

        var invoiceService = scopedServices.GetService<IInvoiceService>();
        if (invoiceService is null)
        {
            return null;
        }

        using (scopedServices.GetService<IStoreContext>()?.BeginAllStoresScope())
        {
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
            return invoice?.StoreId;
        }
    }

    private static async Task<Guid?> ResolveOrderStoreIdAsync(
        IServiceProvider scopedServices,
        Guid orderId,
        IMerchelloAutomateAuthorizer? explicitAuthorizer,
        CancellationToken cancellationToken)
    {
        if (!NeedsStoreLookup(scopedServices, explicitAuthorizer))
        {
            return null;
        }

        var efScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efScopeProvider is not null)
        {
            using var efScope = efScopeProvider.CreateScope();
            var storeId = await efScope.ExecuteWithContextAsync(async db =>
                await db.Orders
                    .AsNoTracking()
                    .Where(o => o.Id == orderId)
                    .Select(o => o.StoreId ?? (o.Invoice != null ? o.Invoice.StoreId : null))
                    .FirstOrDefaultAsync(cancellationToken));
            efScope.Complete();
            return storeId;
        }

        var invoiceService = scopedServices.GetService<IInvoiceService>();
        if (invoiceService is null)
        {
            return null;
        }

        using (scopedServices.GetService<IStoreContext>()?.BeginAllStoresScope())
        {
            var order = await invoiceService.GetOrderWithDetailsAsync(orderId, cancellationToken);
            return order?.StoreId ?? order?.Invoice?.StoreId;
        }
    }

    private static async Task<Guid?> ResolveDraftOrderStoreIdAsync(
        IServiceProvider scopedServices,
        Guid draftOrderId,
        IMerchelloAutomateAuthorizer? explicitAuthorizer,
        CancellationToken cancellationToken)
    {
        if (!NeedsStoreLookup(scopedServices, explicitAuthorizer))
        {
            return null;
        }

        var efScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efScopeProvider is not null)
        {
            using var efScope = efScopeProvider.CreateScope();
            var storeId = await efScope.ExecuteWithContextAsync(async db =>
                await db.DraftOrders
                    .AsNoTracking()
                    .Where(d => d.Id == draftOrderId)
                    .Select(d => d.StoreId)
                    .FirstOrDefaultAsync(cancellationToken));
            efScope.Complete();
            return storeId;
        }

        var draftOrderService = scopedServices.GetService<IDraftOrderService>();
        if (draftOrderService is null)
        {
            return null;
        }

        using (scopedServices.GetService<IStoreContext>()?.BeginAllStoresScope())
        {
            var draft = await draftOrderService.GetByIdAsync(draftOrderId, cancellationToken);
            return draft?.StoreId;
        }
    }

    private static async Task<Guid?> ResolveShipmentStoreIdAsync(
        IServiceProvider scopedServices,
        Guid shipmentId,
        IMerchelloAutomateAuthorizer? explicitAuthorizer,
        CancellationToken cancellationToken)
    {
        if (!NeedsStoreLookup(scopedServices, explicitAuthorizer))
        {
            return null;
        }

        var efScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efScopeProvider is null)
        {
            return null;
        }

        using var efScope = efScopeProvider.CreateScope();
        var storeId = await efScope.ExecuteWithContextAsync(async db =>
            await db.Shipments
                .AsNoTracking()
                .Where(s => s.Id == shipmentId)
                .Select(s => s.Order.StoreId ?? (s.Order.Invoice != null ? s.Order.Invoice.StoreId : null))
                .FirstOrDefaultAsync(cancellationToken));
        efScope.Complete();
        return storeId;
    }

    private static async Task<Guid?> ResolveProductFeedStoreIdAsync(
        IServiceProvider scopedServices,
        Guid feedId,
        IMerchelloAutomateAuthorizer? explicitAuthorizer,
        CancellationToken cancellationToken)
    {
        if (!NeedsStoreLookup(scopedServices, explicitAuthorizer))
        {
            return null;
        }

        var efScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efScopeProvider is null)
        {
            return null;
        }

        using var efScope = efScopeProvider.CreateScope();
        var storeId = await efScope.ExecuteWithContextAsync(async db =>
            await db.ProductFeeds
                .AsNoTracking()
                .Where(f => f.Id == feedId)
                .Select(f => f.StoreId)
                .FirstOrDefaultAsync(cancellationToken));
        efScope.Complete();
        return storeId;
    }

    private static async Task<Guid?> ResolveSubscriptionStoreIdAsync(
        IServiceProvider scopedServices,
        Guid subscriptionId,
        IMerchelloAutomateAuthorizer? explicitAuthorizer,
        CancellationToken cancellationToken)
    {
        if (!NeedsStoreLookup(scopedServices, explicitAuthorizer))
        {
            return null;
        }

        var efScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efScopeProvider is not null)
        {
            using var efScope = efScopeProvider.CreateScope();
            var storeId = await efScope.ExecuteWithContextAsync(async db =>
                await db.Subscriptions
                    .AsNoTracking()
                    .Where(s => s.Id == subscriptionId)
                    .Select(s => s.StoreId)
                    .FirstOrDefaultAsync(cancellationToken));
            efScope.Complete();
            return storeId;
        }

        var subscriptionService = scopedServices.GetService<ISubscriptionService>();
        if (subscriptionService is null)
        {
            return null;
        }

        using (scopedServices.GetService<IStoreContext>()?.BeginAllStoresScope())
        {
            var sub = await subscriptionService.GetByIdAsync(subscriptionId, cancellationToken);
            return sub?.StoreId;
        }
    }

    private static async Task<ActionResult?> AuthorizeStoreForContextAsync(
        IServiceProvider scopedServices,
        ActionContext actionContext,
        Guid storeId,
        CancellationToken cancellationToken,
        IMerchelloAutomateAuthorizer? explicitAuthorizer = null)
    {
        var authorizer = explicitAuthorizer ?? scopedServices.GetService<IMerchelloAutomateAuthorizer>();
        if (authorizer is null)
        {
            return null;
        }

        var serviceAccount = await authorizer.ResolveServiceAccountAsync(actionContext, cancellationToken);
        var storeAuth = await authorizer.AuthorizeStoreAccessAsync(serviceAccount, storeId, cancellationToken);
        if (!storeAuth.Authorized)
        {
            var reason = storeAuth.FailureReason ?? $"Workspace Service Account does not have access to store '{storeId}'.";
            actionContext.LogError(reason);
            return FailAuth(reason);
        }

        return null;
    }
}
