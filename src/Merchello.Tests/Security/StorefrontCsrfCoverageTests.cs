using System.Reflection;
using Merchello.Controllers;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// S14-04: Assembly-wide reflection sweep over EVERY non-backoffice controller in <c>Merchello</c>
/// ensuring no storefront controller silently ships a cookie-authenticated or simple-POST-eligible
/// mutating endpoint without CSRF or antiforgery enforcement.
/// </summary>
public class StorefrontCsrfCoverageTests
{
    private static readonly HashSet<string> MutatingHttpMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "POST",
        "PUT",
        "DELETE",
        "PATCH"
    };

    /// <summary>
    /// Explicitly audited non-backoffice controllers that authenticate via cryptographic signatures,
    /// OAuth bearer tokens, RFC 8058 one-click email unsubscribe tokens, or anonymous rate-limited telemetry.
    /// </summary>
    private static readonly HashSet<string> AuditedNonCookieControllers = new(StringComparer.Ordinal)
    {
        "PaymentWebhookController",
        "FulfilmentWebhookController",
        "UcpCartController",
        "UcpCatalogController",
        "UcpCheckoutSessionsController",
        "UcpOrdersController",
        "McpEndpointController",
        "McpOAuthController",
        "BackInStockUnsubscribeController",
        "CheckoutRecoveryUnsubscribeController",
        "CustomerMarketingConsentController",
        "CheckoutLogApiController"
    };

    /// <summary>
    /// Explicitly audited storefront actions whose routes are invoked directly by external browser redirects
    /// (3DS ACS form POSTs), RFC 8058 mail clients, or require an unguessable high-entropy bearer token in the URL.
    /// </summary>
    private static readonly HashSet<string> AuditedNonCsrfActions = new(StringComparer.Ordinal)
    {
        "CheckoutPaymentsApiController.WorldPayThreeDsReturn",
        "CheckoutPaymentsApiController.OpayoThreeDsReturn",
        "ReviewSubmissionController.ConfirmUnsubscribe",
        "DraftOrderCheckoutController.StartDraftCheckout"
    };

    /// <summary>
    /// Cookie-authenticated account/vault/post-purchase controllers where EVERY mutating action must enforce
    /// <c>StorefrontCsrfValidator</c> or ASP.NET Core antiforgery (even JSON or DELETE actions).
    /// </summary>
    private static readonly HashSet<string> AllMutationsRequireCsrfControllers = new(StringComparer.Ordinal)
    {
        "CustomerAccountApiController",
        "StorefrontSavedPaymentMethodsController",
        "PostPurchaseUpsellController",
        "CustomerAccountActivationController",
        "OrderStatusController"
    };

    [Fact]
    public void S14_04_AllNonBackofficeControllers_SimplePostAndMemberMutations_EnforceCsrfOrAntiforgery()
    {
        var assembly = typeof(MerchelloApiControllerBase).Assembly;
        var repoRoot = FindRepoRoot();
        var controllersDir = Path.Combine(repoRoot, "src", "Merchello", "Controllers");

        var nonBackofficeControllers = assembly.GetTypes()
            .Where(t => !t.IsAbstract &&
                        typeof(ControllerBase).IsAssignableFrom(t) &&
                        !typeof(MerchelloApiControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        nonBackofficeControllers.Count.ShouldBeGreaterThanOrEqualTo(20);

        var discoveredControllerNames = nonBackofficeControllers.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var discoveredMutatingActions = new HashSet<string>(StringComparer.Ordinal);
        var uncoveredActions = new List<string>();
        var coveredSimpleOrAuthActions = 0;

        foreach (var controller in nonBackofficeControllers)
        {
            if (AuditedNonCookieControllers.Contains(controller.Name))
            {
                continue;
            }

            var isApiController = controller.GetCustomAttribute<ApiControllerAttribute>(inherit: true) != null;
            var hasClassAntiforgery =
                controller.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(inherit: true) != null ||
                controller.GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>(inherit: true) != null;

            var sourcePath = Path.Combine(controllersDir, $"{controller.Name}.cs");
            var sourceCode = File.Exists(sourcePath) ? File.ReadAllText(sourcePath) : string.Empty;

            var actions = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName &&
                            m.DeclaringType == controller &&
                            m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any())
                .ToList();

            foreach (var action in actions)
            {
                var methods = action
                    .GetCustomAttributes(inherit: true)
                    .OfType<IActionHttpMethodProvider>()
                    .SelectMany(p => p.HttpMethods)
                    .ToList();

                if (!methods.Any(MutatingHttpMethods.Contains))
                {
                    continue;
                }

                var actionKey = $"{controller.Name}.{action.Name}";
                discoveredMutatingActions.Add(actionKey);

                if (AuditedNonCsrfActions.Contains(actionKey))
                {
                    continue;
                }

                var requiresExplicitCsrf =
                    AllMutationsRequireCsrfControllers.Contains(controller.Name) ||
                    IsSimpleRequestEligiblePost(isApiController, action, methods);

                if (!requiresExplicitCsrf)
                {
                    continue;
                }

                var hasActionAntiforgery =
                    hasClassAntiforgery ||
                    action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(inherit: true) != null ||
                    action.GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>(inherit: true) != null;

                var invokesValidatorInBody = MethodBodyReferencesCsrfValidation(sourceCode, action.Name);

                if (hasActionAntiforgery || invokesValidatorInBody)
                {
                    coveredSimpleOrAuthActions++;
                }
                else
                {
                    uncoveredActions.Add($"{actionKey} [{string.Join(",", methods)}]");
                }
            }
        }

        var staleNonCookieAllowlist = AuditedNonCookieControllers
            .Where(name => !discoveredControllerNames.Contains(name))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
        var staleActionAllowlist = AuditedNonCsrfActions
            .Where(key => !discoveredMutatingActions.Contains(key))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        coveredSimpleOrAuthActions.ShouldBeGreaterThanOrEqualTo(35, "Expected at least 35 CSRF-protected storefront actions");
        uncoveredActions.ShouldBeEmpty(
            $"Storefront mutating actions missing CSRF / antiforgery validation: {string.Join("; ", uncoveredActions)}");
        staleNonCookieAllowlist.ShouldBeEmpty(
            $"AuditedNonCookieControllers contains stale entries: {string.Join(", ", staleNonCookieAllowlist)}");
        staleActionAllowlist.ShouldBeEmpty(
            $"AuditedNonCsrfActions contains stale entries: {string.Join(", ", staleActionAllowlist)}");
    }

    private static bool IsSimpleRequestEligiblePost(
        bool isApiController,
        MethodInfo action,
        List<string> httpMethods)
    {
        if (!httpMethods.Any(m => string.Equals(m, "POST", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!isApiController)
        {
            return true;
        }

        var nullabilityContext = new NullabilityInfoContext();
        var hasRequiredNonNullableJsonBody = false;

        foreach (var param in action.GetParameters())
        {
            if (typeof(IFormFile).IsAssignableFrom(param.ParameterType) ||
                typeof(IFormFileCollection).IsAssignableFrom(param.ParameterType) ||
                param.GetCustomAttribute<FromFormAttribute>(inherit: true) != null)
            {
                return true;
            }

            if (param.GetCustomAttribute<FromBodyAttribute>(inherit: true) != null)
            {
                var nullability = nullabilityContext.Create(param);
                if (!param.HasDefaultValue && nullability.WriteState != NullabilityState.Nullable)
                {
                    hasRequiredNonNullableJsonBody = true;
                }
            }
        }

        return !hasRequiredNonNullableJsonBody;
    }

    private static bool MethodBodyReferencesCsrfValidation(string controllerSource, string methodName)
    {
        if (string.IsNullOrEmpty(controllerSource))
        {
            return false;
        }

        var signatureIndex = controllerSource.IndexOf($" {methodName}(", StringComparison.Ordinal);
        if (signatureIndex < 0)
        {
            return false;
        }

        var bodyStart = controllerSource.IndexOf('{', signatureIndex);
        if (bodyStart < 0)
        {
            return false;
        }

        var depth = 0;
        var bodyEnd = bodyStart;
        for (var i = bodyStart; i < controllerSource.Length; i++)
        {
            if (controllerSource[i] == '{')
            {
                depth++;
            }
            else if (controllerSource[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    bodyEnd = i;
                    break;
                }
            }
        }

        var methodBody = controllerSource.Substring(bodyStart, bodyEnd - bodyStart + 1);
        return methodBody.Contains("StorefrontCsrfValidator.ValidateAsync", StringComparison.Ordinal) ||
               methodBody.Contains("ValidateCsrfProtectionAsync", StringComparison.Ordinal) ||
               methodBody.Contains("ValidateCsrfAsync", StringComparison.Ordinal) ||
               methodBody.Contains("antiforgery.ValidateRequestAsync", StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Merchello.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing src/Merchello.sln.");
    }
}
