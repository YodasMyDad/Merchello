using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Base;

/// <summary>
/// Base class for Merchello Umbraco Automate actions.
/// Resolves scoped Merchello services via <see cref="IServiceScopeFactory"/> per execution and
/// standardizes validation, logging, and <see cref="CrudResult{T}"/> error mapping.
/// </summary>
public abstract class MerchelloActionBase<TSettings, TOutput>(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : ActionBase<TSettings, TOutput>(infrastructure)
    where TSettings : class, new()
    where TOutput : class
{
    protected IServiceScopeFactory ServiceScopeFactory { get; } = serviceScopeFactory;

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

    protected static string FormatActorName(ActionContext context)
    {
        var automationName = context.ExecutionContext?.AutomationName;
        return !string.IsNullOrWhiteSpace(automationName)
            ? $"Automate: {automationName}"
            : "Umbraco Automate";
    }

    protected static Guid? GetActorUserId(ActionContext context)
    {
        var key = context.ExecutionContext?.ServiceAccountKey ?? Guid.Empty;
        return key != Guid.Empty ? key : null;
    }

    /// <summary>
    /// Runs an Automate action callback inside an explicit <see cref="IStoreContext"/> scope when an
    /// optional StoreId or StoreKey is provided, enforcing Workspace Service Account store RBAC when
    /// <paramref name="actionContext"/> is supplied.
    /// </summary>
    protected static async Task<ActionResult> RunInOptionalStoreScopeAsync(
        IServiceProvider scopedServices,
        string? storeIdOrKey,
        Func<Task<ActionResult>> callback,
        CancellationToken cancellationToken,
        ActionContext? actionContext = null)
    {
        if (string.IsNullOrWhiteSpace(storeIdOrKey))
        {
            if (actionContext is not null)
            {
                var defaultStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
                var defaultStore = defaultStoreService is not null
                    ? await defaultStoreService.GetDefaultStoreAsync(cancellationToken)
                    : null;
                if (defaultStore is not null)
                {
                    var defaultAuthFailure = await AuthorizeStoreForContextAsync(scopedServices, actionContext, defaultStore.Id, cancellationToken);
                    if (defaultAuthFailure is not null)
                    {
                        return defaultAuthFailure;
                    }
                }
            }

            return await callback();
        }

        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
        if (storeContext is null || multiStoreService is null)
        {
            return await callback();
        }

        var trimmed = storeIdOrKey.Trim();
        var store = Guid.TryParse(trimmed, out var parsedId)
            ? await multiStoreService.GetStoreByIdAsync(parsedId, cancellationToken)
            : await multiStoreService.GetStoreByKeyAsync(trimmed, cancellationToken);

        if (store is null)
        {
            return FailValidation($"Store '{trimmed}' was not found.");
        }

        if (actionContext is not null)
        {
            var storeAuthFailure = await AuthorizeStoreForContextAsync(scopedServices, actionContext, store.Id, cancellationToken);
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
    /// Enters an explicit <see cref="IStoreContext"/> scope when an Automate action specifies an optional StoreId or StoreKey.
    /// Prefer <see cref="RunInOptionalStoreScopeAsync"/> when calling code that opens nested DI scopes.
    /// </summary>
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
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();

        Guid? targetStoreId = null;
        if (paymentService is not null)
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

        if (!targetStoreId.HasValue || targetStoreId.Value == Guid.Empty)
        {
            var defaultStore = multiStoreService is not null
                ? await multiStoreService.GetDefaultStoreAsync(cancellationToken)
                : null;
            if (defaultStore is not null)
            {
                var defaultStoreAuthFailure = await AuthorizeStoreForContextAsync(
                    scopedServices,
                    actionContext,
                    defaultStore.Id,
                    cancellationToken,
                    explicitAuthorizer);
                if (defaultStoreAuthFailure is not null)
                {
                    return defaultStoreAuthFailure;
                }
            }

            return await callback();
        }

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

        if (storeContext is null || multiStoreService is null)
        {
            return await callback();
        }

        var store = await multiStoreService.GetStoreByIdAsync(targetStoreId.Value, cancellationToken);
        if (store is null)
        {
            return FailValidation($"Store '{targetStoreId.Value}' was not found.");
        }

        using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
        {
            return await callback();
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
