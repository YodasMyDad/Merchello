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
}
