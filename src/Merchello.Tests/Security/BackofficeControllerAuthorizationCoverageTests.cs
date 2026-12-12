using System.Reflection;
using Merchello.Authorization;
using Merchello.Controllers;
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
        "Merchello.Deploy"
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
}
