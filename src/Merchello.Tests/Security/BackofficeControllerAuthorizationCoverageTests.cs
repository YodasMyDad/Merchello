using System.Reflection;
using Merchello.Authorization;
using Merchello.Controllers;
using Merchello.Core.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.SignalR;
using OpenIddict.Validation.AspNetCore;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Web.Common.Routing;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// Guardrail reflection test ensuring every backoffice controller action inheriting from
/// <see cref="MerchelloApiControllerBase"/> declares an explicit granular Merchello policy
/// (or belongs to the strictly audited shared-shell / dynamic-enforcement allowlist).
/// </summary>
public class BackofficeControllerAuthorizationCoverageTests
{
    private static readonly HashSet<string> KnownGranularPolicies =
        typeof(MerchelloAuthorizationPolicies)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Where(p => !string.Equals(p, MerchelloAuthorizationPolicies.SectionAccessMerchello, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Explicitly audited endpoints intentionally guarded only by SectionAccessMerchello (shared shell/lookups)
    /// or performing dynamic per-resource authorization inside the action body.
    /// </summary>
    private static readonly HashSet<string> AuditedAllowlist = new(StringComparer.Ordinal)
    {
        // Shared shell & permissions bootstrap
        "MerchelloApiController.Ping",
        "PermissionsApiController.GetCurrentUserPermissions",
        "SetupApiController.GetStatus",

        // Shared non-sensitive settings lookups consumed by all backoffice views
        "SettingsApiController.GetSettings",
        "SettingsApiController.GetCurrencies",
        "SettingsApiController.GetCountries",
        "SettingsApiController.GetRegions",
        "SettingsApiController.GetProductOptionSettings",
        "SettingsApiController.GetDescriptionEditorSettings",

        // Dynamically authorized inside the action body via ActionMetadata.RequiredPermission
        "ActionsApiController.GetActions",
        "ActionsApiController.ExecuteAction",
        "ActionsApiController.DownloadAction",

        // Dynamically authorized inside every action body by DataSyncEntityType + Direction
        "DataSyncApiController.GetOverview",
        "DataSyncApiController.GetAdapters",
        "DataSyncApiController.UploadSession",
        "DataSyncApiController.PullFromShopifyApi",
        "DataSyncApiController.GetSession",
        "DataSyncApiController.UpdateSession",
        "DataSyncApiController.GetSessionGrid",
        "DataSyncApiController.PatchSessionCells",
        "DataSyncApiController.ApplyAutoFix",
        "DataSyncApiController.CommitSession",
        "DataSyncApiController.StartExport",
        "DataSyncApiController.GetRuns",
        "DataSyncApiController.GetRun",
        "DataSyncApiController.GetRunIssues",
        "DataSyncApiController.CancelRun",
        "DataSyncApiController.RevertRun",
        "DataSyncApiController.DownloadRunArtifact",
        "DataSyncApiController.GetPresets",
        "DataSyncApiController.SavePreset",
        "DataSyncApiController.DeletePreset",
        "DataSyncApiController.DownloadTemplate",
        "StoresApiController.GetAccessibleStores",
        "LocalizationApiController.GetLanguages",
    };

    private static readonly HashSet<string> ReadOnlyGranularPolicies = new(StringComparer.Ordinal)
    {
        MerchelloAuthorizationPolicies.CatalogRead,
        MerchelloAuthorizationPolicies.OrdersRead,
        MerchelloAuthorizationPolicies.DiscountsRead,
        MerchelloAuthorizationPolicies.CustomersRead,
        MerchelloAuthorizationPolicies.ReportsRead,
        MerchelloAuthorizationPolicies.SettingsRead,
        MerchelloAuthorizationPolicies.ReviewsRead,
        MerchelloAuthorizationPolicies.CatalogReadOrOrdersRead,
        MerchelloAuthorizationPolicies.OrdersReadOrReportsRead,
        MerchelloAuthorizationPolicies.OrdersReadOrCustomersRead,
        MerchelloAuthorizationPolicies.DiscountsReadOrReportsRead,
        MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead,
        MerchelloAuthorizationPolicies.ReportsReadOrSettingsRead,
        MerchelloAuthorizationPolicies.AuditExport,
        MerchelloAuthorizationPolicies.BackofficeGlobalSearch,
    };

    /// <summary>
    /// Explicitly audited POST actions that perform read-only diagnostic execution, batch lookup, validation,
    /// rendering, or preview calculation without mutating persisted state, and therefore legitimately inherit
    /// or declare a read-only policy. Never add PUT, DELETE, PATCH, or state-mutating POST actions here.
    /// </summary>
    private static readonly HashSet<string> AuditedReadOnlyMutatingVerbActions = new(StringComparer.Ordinal)
    {
        "AuditTrailApiController.Export",
        "ConfigSyncApiController.PreviewImport",
        "CustomerSegmentsApiController.PreviewCriteria",
        "CustomerSegmentsApiController.ValidateCriteria",
        "DocumentTemplatesApiController.PreviewDocumentTemplate",
        "EmailConfigurationApiController.PreviewDraft",
        "GiftCardsApiController.FindGiftCardByCode",
        "GiftCardsApiController.SearchGiftCards",
        "HealthChecksApiController.RunCheck",
        "McpAdminApiController.RunSelfTest",
        "OrdersApiController.BatchPrintOrders",
        "ProductFeedsApiController.Validate",
        "ProductSyncApiController.ValidateImport",
        "ProductsApiController.GetVariantsByIds",
        "ProductsApiController.PreviewAddonPrice",
        "ProductsApiController.PreviewSmartCollectionRules",
        "TaxApiController.PreviewCustomItemTax",
    };

    private static readonly HashSet<string> MutatingHttpMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "POST",
        "PUT",
        "DELETE",
        "PATCH",
    };

    /// <summary>
    /// Explicitly audited public webhook receivers mounted under <c>umbraco/merchello/webhooks/*</c>
    /// that authenticate via cryptographic webhook signatures rather than backoffice cookie sessions.
    /// </summary>
    private static readonly HashSet<string> AuditedPublicUmbracoWebhookControllers = new(StringComparer.Ordinal)
    {
        "FulfilmentWebhookController",
        "PaymentWebhookController"
    };

    private static readonly string[] MerchelloAssemblyNames =
    [
        "Merchello",
        "Merchello.Core",
        "Merchello.AI",
        "Merchello.Automate",
        "Merchello.uSync",
        "Merchello.Deploy",
        "Merchello.Search"
    ];

    [Fact]
    public void AllBackofficeControllerActions_HaveGranularPolicyOrAuditedAllowlistEntry()
    {
        var baseAuthorize = typeof(MerchelloApiControllerBase)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .ToList();
        baseAuthorize.ShouldContain(MerchelloAuthorizationPolicies.SectionAccessMerchello);
        typeof(MerchelloApiControllerBase).GetCustomAttribute<AllowAnonymousAttribute>(inherit: true).ShouldBeNull();

        var assemblies = MerchelloAssemblyNames
            .Select(Assembly.Load)
            .Distinct()
            .ToList();

        var controllers = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(MerchelloApiControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        controllers.Count.ShouldBeGreaterThanOrEqualTo(36);

        var uncoveredActions = new List<string>();
        var unknownPolicies = new List<string>();
        var unexpectedAllowAnonymous = new List<string>();
        var discoveredActionKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var controller in controllers)
        {
            if (controller.GetCustomAttribute<AllowAnonymousAttribute>(inherit: true) != null)
            {
                unexpectedAllowAnonymous.Add(controller.Name);
            }

            var classPolicies = controller
                .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Select(a => a.Policy)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            var actions = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName &&
                            m.DeclaringType != typeof(ControllerBase) &&
                            m.DeclaringType != typeof(object) &&
                            (m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any() ||
                             m.GetCustomAttributes(inherit: true).OfType<IRouteTemplateProvider>().Any()));

            foreach (var action in actions)
            {
                var actionKey = $"{controller.Name}.{action.Name}";
                discoveredActionKeys.Add(actionKey);
                if (action.GetCustomAttribute<AllowAnonymousAttribute>(inherit: true) != null)
                {
                    unexpectedAllowAnonymous.Add(actionKey);
                }

                var actionPolicies = action
                    .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                    .Select(a => a.Policy)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToList();

                var allAppliedPolicies = classPolicies.Concat(actionPolicies).ToList();
                var hasGranular = false;

                foreach (var policy in allAppliedPolicies)
                {
                    if (string.Equals(policy, MerchelloAuthorizationPolicies.SectionAccessMerchello, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (KnownGranularPolicies.Contains(policy!))
                    {
                        hasGranular = true;
                    }
                    else
                    {
                        unknownPolicies.Add($"{actionKey} -> {policy}");
                    }
                }

                if (!hasGranular && !AuditedAllowlist.Contains(actionKey))
                {
                    uncoveredActions.Add(actionKey);
                }
            }
        }

        var staleAllowlistEntries = AuditedAllowlist
            .Where(entry => !discoveredActionKeys.Contains(entry))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        unexpectedAllowAnonymous.ShouldBeEmpty(
            $"Backoffice controllers/actions must never carry [AllowAnonymous]: {string.Join(", ", unexpectedAllowAnonymous)}");
        unknownPolicies.ShouldBeEmpty();
        uncoveredActions.ShouldBeEmpty(
            $"Backoffice actions missing granular [Authorize(Policy = ...)] attribute: {string.Join(", ", uncoveredActions)}");
        staleAllowlistEntries.ShouldBeEmpty(
            $"AuditedAllowlist contains stale entries that no longer match any action: {string.Join(", ", staleAllowlistEntries)}");
    }

    [Fact]
    public void AllMutatingBackofficeControllerActions_MustNotRelySolelyOnReadOnlyPolicies()
    {
        var assemblies = MerchelloAssemblyNames
            .Select(Assembly.Load)
            .Distinct()
            .ToList();

        var controllers = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(MerchelloApiControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        var readOnlyMutatingActions = new List<string>();
        var discoveredMutatingActionKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var controller in controllers)
        {
            var classPolicies = controller
                .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Select(a => a.Policy)
                .Where(p => !string.IsNullOrWhiteSpace(p) &&
                            !string.Equals(p, MerchelloAuthorizationPolicies.SectionAccessMerchello, StringComparison.Ordinal))
                .ToList();

            var actions = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName &&
                            m.DeclaringType != typeof(ControllerBase) &&
                            m.DeclaringType != typeof(object) &&
                            m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any());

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
                discoveredMutatingActionKeys.Add(actionKey);

                if (AuditedAllowlist.Contains(actionKey) ||
                    AuditedReadOnlyMutatingVerbActions.Contains(actionKey))
                {
                    continue;
                }

                var actionPolicies = action
                    .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                    .Select(a => a.Policy)
                    .Where(p => !string.IsNullOrWhiteSpace(p) &&
                                !string.Equals(p, MerchelloAuthorizationPolicies.SectionAccessMerchello, StringComparison.Ordinal))
                    .ToList();

                var granularPolicies = classPolicies.Concat(actionPolicies).Distinct(StringComparer.Ordinal).ToList();
                if (granularPolicies.Count > 0 && granularPolicies.All(p => ReadOnlyGranularPolicies.Contains(p!)))
                {
                    readOnlyMutatingActions.Add($"{actionKey} [{string.Join(",", methods)}] -> {string.Join(", ", granularPolicies)}");
                }
            }
        }

        var staleReadOnlyAllowlist = AuditedReadOnlyMutatingVerbActions
            .Where(entry => !discoveredMutatingActionKeys.Contains(entry))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        readOnlyMutatingActions.ShouldBeEmpty(
            $"Mutating backoffice actions must not rely solely on *Read policies: {string.Join("; ", readOnlyMutatingActions)}");
        staleReadOnlyAllowlist.ShouldBeEmpty(
            $"AuditedReadOnlyMutatingVerbActions contains stale entries: {string.Join(", ", staleReadOnlyAllowlist)}");
    }

    [Fact]
    public void AllBackofficeRouteControllersAndSignalRHubsAcrossMerchelloAssemblies_EnforceMerchelloSectionPolicy()
    {
        var assemblies = MerchelloAssemblyNames
            .Select(Assembly.Load)
            .Distinct()
            .ToList();

        var strayBackofficeControllers = new List<string>();
        var unprotectedHubs = new List<string>();
        var anonymousHubMembers = new List<string>();
        var discoveredHubs = new List<Type>();

        foreach (var assembly in assemblies)
        {
            foreach (var type in assembly.GetTypes().Where(t => !t.IsAbstract))
            {
                if (typeof(ControllerBase).IsAssignableFrom(type) &&
                    !typeof(MerchelloApiControllerBase).IsAssignableFrom(type) &&
                    !AuditedPublicUmbracoWebhookControllers.Contains(type.Name))
                {
                    var hasBackOfficeRouteAttr = type.GetCustomAttribute<BackOfficeRouteAttribute>(inherit: true) != null;
                    var hasUmbracoRouteTemplate = type
                        .GetCustomAttributes(inherit: true)
                        .OfType<IRouteTemplateProvider>()
                        .Any(r => !string.IsNullOrWhiteSpace(r.Template) &&
                                  (r.Template.StartsWith("umbraco/", StringComparison.OrdinalIgnoreCase) ||
                                   r.Template.StartsWith("/umbraco/", StringComparison.OrdinalIgnoreCase)));

                    if (hasBackOfficeRouteAttr || hasUmbracoRouteTemplate)
                    {
                        strayBackofficeControllers.Add(type.FullName ?? type.Name);
                    }
                }

                if (typeof(Hub).IsAssignableFrom(type))
                {
                    discoveredHubs.Add(type);

                    var hasSectionPolicy = type
                        .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                        .Any(a => string.Equals(a.Policy, MerchelloAuthorizationPolicies.SectionAccessMerchello, StringComparison.Ordinal));
                    if (!hasSectionPolicy)
                    {
                        unprotectedHubs.Add(type.FullName ?? type.Name);
                    }

                    if (type.GetCustomAttribute<AllowAnonymousAttribute>(inherit: true) != null)
                    {
                        anonymousHubMembers.Add(type.FullName ?? type.Name);
                    }

                    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (!method.IsSpecialName && method.GetCustomAttribute<AllowAnonymousAttribute>(inherit: true) != null)
                        {
                            anonymousHubMembers.Add($"{type.Name}.{method.Name}");
                        }
                    }
                }
            }
        }

        discoveredHubs.Count.ShouldBeGreaterThanOrEqualTo(2);
        strayBackofficeControllers.ShouldBeEmpty(
            $"Backoffice controllers must inherit MerchelloApiControllerBase: {string.Join(", ", strayBackofficeControllers)}");
        unprotectedHubs.ShouldBeEmpty(
            $"SignalR hubs must enforce SectionAccessMerchello: {string.Join(", ", unprotectedHubs)}");
        anonymousHubMembers.ShouldBeEmpty(
            $"SignalR hubs/methods must never carry [AllowAnonymous]: {string.Join(", ", anonymousHubMembers)}");
    }

    [Fact]
    public void AllRegisteredMerchelloPolicies_IncludeBothOpenIddictAndBackOfficeCookieAuthenticationSchemes()
    {
        var options = new AuthorizationOptions();
        MerchelloAuthorizationPolicies.Register(options);

        var allPolicyNames = typeof(MerchelloAuthorizationPolicies)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        allPolicyNames.Count.ShouldBeGreaterThan(10);

        foreach (var policyName in allPolicyNames)
        {
            var policy = options.GetPolicy(policyName);
            policy.ShouldNotBeNull($"Policy '{policyName}' was not registered.");
            policy.AuthenticationSchemes.ShouldContain(
                OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme,
                $"Policy '{policyName}' must allow OpenIddict bearer authentication.");
            policy.AuthenticationSchemes.ShouldContain(
                Constants.Security.BackOfficeAuthenticationType,
                $"Policy '{policyName}' must allow Umbraco 19 BackOffice cookie authentication.");
        }
    }

    /// <summary>
    /// Explicitly audited mutating actions guarded by <see cref="MerchelloAuthorizationPolicies.AnyMerchelloCapability"/>
    /// that enforce exact per-scope / per-proposal permissions inside the action/service layer (MCP OAuth consent &
    /// proposal execution/rejection/handoff).
    /// </summary>
    private static readonly HashSet<string> AuditedDynamicCapabilityMutatingActions = new(StringComparer.Ordinal)
    {
        "McpAdminApiController.ApproveAuthorizeRequest",
        "McpAdminApiController.DenyAuthorizeRequest",
        "McpProposalsApiController.ExecuteProposal",
        "McpProposalsApiController.CancelProposal"
    };

    [Fact]
    public void S14_03_AllMutatingBackofficeActions_MustNotBeSatisfiableByReadOnlyPermissions()
    {
        // Evaluate actual registered AuthorizationOptions policies against a synthetic read-only principal
        // holding EVERY *.Read capability verb (catches mixed OR policies like SettingsReadOrProvidersManage,
        // OrdersWriteOrCustomersRead, or AnyMerchelloCapability accidentally applied to mutating actions).
        var authOptions = new AuthorizationOptions();
        MerchelloAuthorizationPolicies.Register(authOptions);

        var readOnlyVerbs = MerchelloPermissions.All
            .Where(p => p.EndsWith(".Read", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        readOnlyVerbs.ShouldNotBeEmpty();

        var assemblies = MerchelloAssemblyNames
            .Select(Assembly.Load)
            .Distinct()
            .ToList();

        var controllers = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(MerchelloApiControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        var readOnlyBypassableMutations = new List<string>();
        var discoveredMutatingActionKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var controller in controllers)
        {
            var classPolicies = controller
                .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Select(a => a.Policy)
                .Where(p => !string.IsNullOrWhiteSpace(p) &&
                            !string.Equals(p, MerchelloAuthorizationPolicies.SectionAccessMerchello, StringComparison.Ordinal))
                .ToList();

            var actions = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName &&
                            m.DeclaringType != typeof(ControllerBase) &&
                            m.DeclaringType != typeof(object) &&
                            m.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any());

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
                discoveredMutatingActionKeys.Add(actionKey);

                if (AuditedAllowlist.Contains(actionKey) ||
                    AuditedReadOnlyMutatingVerbActions.Contains(actionKey) ||
                    AuditedDynamicCapabilityMutatingActions.Contains(actionKey))
                {
                    continue;
                }

                var actionPolicies = action
                    .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                    .Select(a => a.Policy)
                    .Where(p => !string.IsNullOrWhiteSpace(p) &&
                                !string.Equals(p, MerchelloAuthorizationPolicies.SectionAccessMerchello, StringComparison.Ordinal))
                    .ToList();

                var appliedGranularPolicies = classPolicies.Concat(actionPolicies).Distinct(StringComparer.Ordinal).ToList();
                appliedGranularPolicies.Count.ShouldBeGreaterThan(0, $"{actionKey} must declare a granular policy");

                // All applied [Authorize(Policy=...)] attributes are AND-combined by ASP.NET Core.
                // A read-only principal bypasses the route if EVERY applied policy is satisfied by readOnlyVerbs.
                var satisfiedByReadOnly = appliedGranularPolicies.All(policyName =>
                {
                    var policy = authOptions.GetPolicy(policyName!);
                    policy.ShouldNotBeNull($"Registered policy '{policyName}' not found for {actionKey}");
                    var permReqs = policy!.Requirements.OfType<MerchelloPermissionRequirement>().ToList();
                    return permReqs.Count > 0 && permReqs.All(req =>
                        req.RequireAll
                            ? req.RequiredPermissions.All(readOnlyVerbs.Contains)
                            : req.RequiredPermissions.Any(readOnlyVerbs.Contains));
                });

                if (satisfiedByReadOnly)
                {
                    readOnlyBypassableMutations.Add(
                        $"{actionKey} [{string.Join(",", methods)}] -> {string.Join(" & ", appliedGranularPolicies)}");
                }
            }
        }

        var staleDynamicAllowlist = AuditedDynamicCapabilityMutatingActions
            .Where(entry => !discoveredMutatingActionKeys.Contains(entry))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        readOnlyBypassableMutations.ShouldBeEmpty(
            $"Mutating backoffice actions must NOT be satisfiable by a read-only principal holding *.Read verbs: {string.Join("; ", readOnlyBypassableMutations)}");
        staleDynamicAllowlist.ShouldBeEmpty(
            $"AuditedDynamicCapabilityMutatingActions contains stale entries: {string.Join(", ", staleDynamicAllowlist)}");
    }

    [Fact]
    public void S14_03_AllProviderTestEndpoints_IncludingGet_MustRequireProvidersManage()
    {
        var assemblies = MerchelloAssemblyNames
            .Select(Assembly.Load)
            .Distinct()
            .ToList();

        var controllers = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(MerchelloApiControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        var violations = new List<string>();
        var discoveredCount = 0;

        foreach (var controller in controllers)
        {
            var isProviderController = controller.Name.EndsWith("ProvidersApiController", StringComparison.Ordinal);
            var classPolicies = controller
                .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Select(a => a.Policy)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToHashSet(StringComparer.Ordinal);

            var actions = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName &&
                            m.DeclaringType != typeof(ControllerBase) &&
                            m.DeclaringType != typeof(object));

            foreach (var action in actions)
            {
                var templates = action
                    .GetCustomAttributes(inherit: true)
                    .OfType<IRouteTemplateProvider>()
                    .Select(r => r.Template)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Cast<string>()
                    .ToList();

                var matchingTestTemplates = templates
                    .Where(t => t.Contains("/test/", StringComparison.OrdinalIgnoreCase) ||
                                t.Contains("-test/", StringComparison.OrdinalIgnoreCase) ||
                                (isProviderController && t.EndsWith("/test", StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                if (matchingTestTemplates.Count == 0)
                {
                    continue;
                }

                discoveredCount++;

                var actionPolicies = action
                    .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                    .Select(a => a.Policy)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToHashSet(StringComparer.Ordinal);

                var allPolicies = classPolicies.Union(actionPolicies, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
                if (!allPolicies.Contains(MerchelloAuthorizationPolicies.ProvidersManage))
                {
                    violations.Add($"{controller.Name}.{action.Name} ({string.Join(", ", matchingTestTemplates)}) -> [{string.Join(", ", allPolicies)}]");
                }
            }
        }

        discoveredCount.ShouldBeGreaterThanOrEqualTo(20);
        violations.ShouldBeEmpty(
            $"All provider and UCP test endpoints (including GET) must require ProvidersManage: {string.Join("; ", violations)}");
    }

    [Fact]
    public void S14_03_AllSavedPaymentMethodDeletionRoutes_MustRequireConsistentCustomersErasePolicy()
    {
        var assemblies = MerchelloAssemblyNames
            .Select(Assembly.Load)
            .Distinct()
            .ToList();

        var controllers = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(MerchelloApiControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        var violations = new List<string>();
        var discoveredRoutes = new List<string>();

        foreach (var controller in controllers)
        {
            var actions = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName &&
                            m.GetCustomAttributes<HttpDeleteAttribute>(inherit: true).Any());

            foreach (var action in actions)
            {
                var templates = action
                    .GetCustomAttributes<HttpDeleteAttribute>(inherit: true)
                    .Select(a => a.Template ?? string.Empty)
                    .Where(t => t.Contains("payment-method", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (templates.Count == 0)
                {
                    continue;
                }

                discoveredRoutes.Add($"{controller.Name}.{action.Name}");
                var policies = action
                    .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                    .Select(a => a.Policy)
                    .ToHashSet(StringComparer.Ordinal);

                if (!policies.Contains(MerchelloAuthorizationPolicies.CustomersErase))
                {
                    violations.Add($"{controller.Name}.{action.Name} ({string.Join(", ", templates)}) -> [{string.Join(", ", policies)}]");
                }
            }
        }

        discoveredRoutes.Count.ShouldBeGreaterThanOrEqualTo(2, "Expected both CustomersApiController and SavedPaymentMethodsApiController revoke routes");
        violations.ShouldBeEmpty(
            $"All backoffice saved payment method revocation/deletion routes must enforce CustomersErase: {string.Join("; ", violations)}");
    }
}
