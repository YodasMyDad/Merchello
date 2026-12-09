using System.Reflection;
using Merchello.Authorization;
using Merchello.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Shouldly;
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
        "DataSyncApiController.AutoMap",
        "DataSyncApiController.ApplyAutoFix",
        "DataSyncApiController.ValidateSession",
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

    [Fact]
    public void AllBackofficeControllerActions_HaveGranularPolicyOrAuditedAllowlistEntry()
    {
        var controllers = typeof(MerchelloApiControllerBase).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && typeof(MerchelloApiControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        controllers.Count.ShouldBeGreaterThanOrEqualTo(36);

        var uncoveredActions = new List<string>();
        var unknownPolicies = new List<string>();

        foreach (var controller in controllers)
        {
            var classPolicies = controller
                .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
                .Select(a => a.Policy)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            var actions = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.GetCustomAttributes<HttpMethodAttribute>(inherit: true).Any());

            foreach (var action in actions)
            {
                var actionKey = $"{controller.Name}.{action.Name}";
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

        unknownPolicies.ShouldBeEmpty();
        uncoveredActions.ShouldBeEmpty(
            $"Backoffice actions missing granular [Authorize(Policy = ...)] attribute: {string.Join(", ", uncoveredActions)}");
    }
}
