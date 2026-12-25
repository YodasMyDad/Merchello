using System.Text.RegularExpressions;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Models;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace Merchello.Upgrade;

/// <summary>
/// Web-host implementation of <see cref="IUpgradeEnvironmentInspector"/> that inspects
/// host checkout/email Razor overrides, custom checkout JS files, Data Protection persistence,
/// and Umbraco User Groups.
/// </summary>
public sealed partial class WebUpgradeEnvironmentInspector(
    IWebHostEnvironment webHostEnvironment,
    IUserGroupService userGroupService,
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IOptions<KeyManagementOptions> keyManagementOptions,
    ILogger<WebUpgradeEnvironmentInspector> logger) : IUpgradeEnvironmentInspector
{
    private const long MaxScannedFileBytes = 512 * 1024;
    private const int MaxFindingsPerScanner = 50;

    private static readonly string[] DeletedCheckoutPartials =
    [
        "_AddressForm.cshtml",
        "_ExpressCheckout.cshtml",
    ];

    private static readonly (string Name, Regex Pattern, string Guidance)[] CheckoutRazorPatterns =
    [
        ("Alpine.js directive / CDN", AlpineRazorRegex(), "v2 removed Alpine.js. Migrate custom markup to <merchello-checkout> Razor slots (data-checkout-slot) or Light-DOM Lit."),
        ("Removed v1 checkout script", RemovedCheckoutScriptRegex(), "v2 replaced legacy checkout JS files with /App_Plugins/Merchello/js/checkout/checkout-app.js."),
        ("Removed MerchelloSinglePageAnalytics", LegacySinglePageAnalyticsRegex(), "Subscribe to checkout events via window.MerchelloCheckout.on(eventName, handler) instead."),
        ("Legacy Alpine.store('checkout')", LegacyAlpineStoreRegex(), "Read checkout state via window.MerchelloCheckout instead of Alpine.store('checkout')."),
        ("Legacy RenderOrderTermsText / Alpine @click", LegacyAlpineClickRegex(), "v2 renders order terms links with data-terms-key instead of Alpine @click handlers."),
    ];

    private static readonly (string Name, Regex Pattern, string Guidance)[] CustomJsPatterns =
    [
        ("Removed adapter-interface.js", AdapterInterfaceRegex(), "Register adapters on window.MerchelloPaymentAdapters or window.MerchelloCheckout.registerAdapter(...) instead."),
        ("Removed Alpine.store('checkout')", LegacyAlpineStoreRegex(), "v2 removed Alpine.js. Read state through the adapter mount context or window.MerchelloCheckout."),
        ("Removed MerchelloSinglePageAnalytics", LegacySinglePageAnalyticsRegex(), "Replace with window.MerchelloCheckout.on(eventName, handler)."),
        ("Removed MerchelloPayment orchestration method", LegacyMerchelloPaymentMethodRegex(), "Legacy MerchelloPayment flow methods were removed in v2; use the Lit checkout adapter lifecycle instead."),
    ];

    private static readonly (string Name, Regex Pattern, string Guidance)[] EmailRazorPatterns =
    [
        ("Context.Request / HttpContext.Request", EmailContextRequestRegex(), "v2 renders emails in an isolated DefaultHttpContext. Use Store.WebsiteUrl from the email view model instead."),
        ("TempData in email view", EmailTempDataRegex(), "TempData is unavailable in v2's isolated email rendering context."),
        ("Request cookies in email view", EmailCookiesRegex(), "Request cookies are empty in v2's isolated email rendering context."),
    ];

    public async Task<UpgradeEnvironmentInspection> InspectAsync(CancellationToken ct = default)
    {
        var userGroupsResponse = await GetUserGroupsAsync(ct);

        var checkoutViewsDir = Path.Combine(webHostEnvironment.ContentRootPath, "Views", "Checkout");
        var hasCustomCheckoutViews = Directory.Exists(checkoutViewsDir) &&
            Directory.EnumerateFiles(checkoutViewsDir, "*.cshtml", SearchOption.AllDirectories).Any();
        var checkoutFindings = hasCustomCheckoutViews
            ? ScanCheckoutViewsDirectory(checkoutViewsDir)
            : [];

        var emailViewsDir = Path.Combine(webHostEnvironment.ContentRootPath, "Views", "Emails");
        var hasCustomEmailViews = Directory.Exists(emailViewsDir) &&
            Directory.EnumerateFiles(emailViewsDir, "*.cshtml", SearchOption.AllDirectories).Any();
        var emailFindings = hasCustomEmailViews
            ? ScanEmailViewsDirectory(emailViewsDir)
            : [];

        var customJsFindings = !string.IsNullOrWhiteSpace(webHostEnvironment.WebRootPath) &&
                               Directory.Exists(webHostEnvironment.WebRootPath)
            ? ScanCustomCheckoutScripts(webHostEnvironment.WebRootPath)
            : [];

        var (hasPersistentDp, dpSummary) = InspectDataProtection();

        return new UpgradeEnvironmentInspection
        {
            UmbracoVersion = GetAssemblyVersion(typeof(Umbraco.Cms.Core.Constants).Assembly),
            MerchelloVersion = GetAssemblyVersion(typeof(Startup).Assembly),
            EnvironmentName = webHostEnvironment.EnvironmentName,
            IsDevelopment = webHostEnvironment.IsDevelopment(),
            HasPersistentDataProtectionKeys = hasPersistentDp,
            DataProtectionSummary = dpSummary,
            CanManageUserGroups = userGroupsResponse.CanManageUserGroups,
            UserGroups = userGroupsResponse.Groups,
            HasCustomCheckoutViews = hasCustomCheckoutViews,
            CheckoutViewFindings = checkoutFindings,
            CustomAdapterJsFindings = customJsFindings,
            HasCustomEmailViews = hasCustomEmailViews,
            EmailViewFindings = emailFindings,
        };
    }

    public async Task<UpgradeUserGroupsResponseDto> GetUserGroupsAsync(CancellationToken ct = default)
    {
        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var canManage = currentUser != null && permissionEvaluator.IsAdministrator(currentUser);
        var groups = new List<UpgradeUserGroupDto>();

        try
        {
            const int pageSize = 200;
            var skip = 0;
            long total;

            do
            {
                ct.ThrowIfCancellationRequested();
                var page = await userGroupService.GetAllAsync(skip, pageSize);
                total = page.Total;
                var items = page.Items.ToList();
                if (items.Count == 0)
                {
                    break;
                }

                foreach (var group in items)
                {
                    var isAdmin = string.Equals(
                        group.Alias,
                        Umbraco.Cms.Core.Constants.Security.AdminGroupAlias,
                        StringComparison.OrdinalIgnoreCase);

                    var hasContent = group.AllowedSections.Contains(
                        Umbraco.Cms.Core.Constants.Applications.Content,
                        StringComparer.OrdinalIgnoreCase);

                    var hasMerchello = group.AllowedSections.Contains(
                        Core.Constants.Sections.Merchello,
                        StringComparer.OrdinalIgnoreCase);

                    var merchelloPermCount = group.Permissions.Count(MerchelloPermissions.IsMerchelloPermission);

                    groups.Add(new UpgradeUserGroupDto
                    {
                        Key = group.Key,
                        Alias = group.Alias,
                        Name = group.Name ?? group.Alias,
                        HasContentAccess = hasContent,
                        HasMerchelloAccess = hasMerchello,
                        MerchelloPermissionCount = merchelloPermCount,
                        IsAdminGroup = isAdmin,
                        RecommendedForAccess = !isAdmin && hasContent && !hasMerchello,
                    });
                }

                skip += items.Count;
            } while (skip < total);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not enumerate Umbraco user groups during upgrade inspection.");
        }

        groups = groups
            .OrderByDescending(g => g.RecommendedForAccess)
            .ThenBy(g => g.IsAdminGroup)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new UpgradeUserGroupsResponseDto
        {
            CanManageUserGroups = canManage,
            Groups = groups,
        };
    }

    public async Task<CrudResult<GrantUserGroupsAccessResultDto>> GrantUserGroupsAccessAsync(
        GrantUserGroupsAccessDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<GrantUserGroupsAccessResultDto>();
        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        if (currentUser == null || !permissionEvaluator.IsAdministrator(currentUser))
        {
            result.AddErrorMessage("Only Umbraco Administrators can grant Merchello section access to user groups.");
            return result;
        }

        if (request == null || request.UserGroupKeys.Count == 0)
        {
            result.AddErrorMessage("Select at least one user group.");
            return result;
        }

        var presetVerbs = ResolvePermissionPreset(request.PermissionPreset);
        if (presetVerbs == null)
        {
            result.AddErrorMessage($"Unknown permission preset '{request.PermissionPreset}'.");
            return result;
        }

        var updatedNames = new List<string>();
        var skippedNames = new List<string>();

        foreach (var groupKey in request.UserGroupKeys.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var group = await userGroupService.GetAsync(groupKey);
            if (group == null)
            {
                skippedNames.Add(groupKey.ToString());
                continue;
            }

            var groupLabel = group.Name ?? group.Alias;
            var changed = false;

            if (!group.AllowedSections.Contains(Core.Constants.Sections.Merchello, StringComparer.OrdinalIgnoreCase))
            {
                group.AddAllowedSection(Core.Constants.Sections.Merchello);
                changed = true;
            }

            foreach (var verb in presetVerbs)
            {
                if (!group.Permissions.Contains(verb, StringComparer.OrdinalIgnoreCase))
                {
                    group.Permissions.Add(verb);
                    changed = true;
                }
            }

            if (!changed)
            {
                skippedNames.Add(groupLabel);
                continue;
            }

            var updateAttempt = await userGroupService.UpdateAsync(group, currentUser.Key);
            if (updateAttempt.Success)
            {
                updatedNames.Add(groupLabel);
            }
            else
            {
                logger.LogWarning(
                    "Failed to grant Merchello section access to user group '{GroupAlias}': {Status}",
                    group.Alias,
                    updateAttempt.Status);
                skippedNames.Add(groupLabel);
            }
        }

        logger.LogInformation(
            "Granted Merchello section access ({Preset}) to {Count} user group(s) via Upgrade Assistant.",
            request.PermissionPreset,
            updatedNames.Count);

        result.ResultObject = new GrantUserGroupsAccessResultDto
        {
            UpdatedCount = updatedNames.Count,
            UpdatedGroupNames = updatedNames,
            SkippedGroupNames = skippedNames,
        };
        return result;
    }

    internal static IReadOnlyList<string>? ResolvePermissionPreset(string? preset)
    {
        return (preset ?? "full").Trim().ToLowerInvariant() switch
        {
            "full" => MerchelloPermissions.All,
            "store-manager" =>
            [
                MerchelloPermissions.Catalog.Read,
                MerchelloPermissions.Catalog.Write,
                MerchelloPermissions.Catalog.Delete,
                MerchelloPermissions.Orders.Read,
                MerchelloPermissions.Orders.Write,
                MerchelloPermissions.Orders.Fulfil,
                MerchelloPermissions.Discounts.Read,
                MerchelloPermissions.Discounts.Write,
                MerchelloPermissions.GiftCards.Manage,
                MerchelloPermissions.Customers.Read,
                MerchelloPermissions.Customers.Write,
                MerchelloPermissions.Reports.Read,
                MerchelloPermissions.Settings.Read,
            ],
            "catalog-editor" =>
            [
                MerchelloPermissions.Catalog.Read,
                MerchelloPermissions.Catalog.Write,
                MerchelloPermissions.Discounts.Read,
                MerchelloPermissions.Discounts.Write,
                MerchelloPermissions.Settings.Read,
            ],
            "order-fulfilment" =>
            [
                MerchelloPermissions.Orders.Read,
                MerchelloPermissions.Orders.Write,
                MerchelloPermissions.Orders.Fulfil,
                MerchelloPermissions.Customers.Read,
                MerchelloPermissions.Catalog.Read,
            ],
            "read-only" =>
            [
                MerchelloPermissions.Catalog.Read,
                MerchelloPermissions.Orders.Read,
                MerchelloPermissions.Discounts.Read,
                MerchelloPermissions.Customers.Read,
                MerchelloPermissions.Reports.Read,
                MerchelloPermissions.Settings.Read,
            ],
            _ => null,
        };
    }

    internal static List<UpgradeAffectedItemDto> ScanCheckoutViewsDirectory(string checkoutViewsDir)
    {
        var findings = new List<UpgradeAffectedItemDto>();
        if (!Directory.Exists(checkoutViewsDir))
        {
            return findings;
        }

        foreach (var file in Directory.EnumerateFiles(checkoutViewsDir, "*.cshtml", SearchOption.AllDirectories))
        {
            if (findings.Count >= MaxFindingsPerScanner)
            {
                break;
            }

            var fileName = Path.GetFileName(file);
            var relativePath = "Views/Checkout/" + Path.GetRelativePath(checkoutViewsDir, file).Replace('\\', '/');

            if (DeletedCheckoutPartials.Contains(fileName, StringComparer.OrdinalIgnoreCase))
            {
                findings.Add(new UpgradeAffectedItemDto
                {
                    Id = $"deleted-partial:{relativePath}",
                    Name = fileName,
                    FilePath = relativePath,
                    MatchedPattern = "Removed v1 partial",
                    Detail = $"{fileName} was removed in v2 (address and express checkout now render inside <merchello-checkout>). Delete this stale override.",
                });
                continue;
            }

            var fileInfo = new FileInfo(file);
            if (fileInfo.Length > MaxScannedFileBytes)
            {
                continue;
            }

            var content = File.ReadAllText(file);

            if (string.Equals(fileName, "_Layout.cshtml", StringComparison.OrdinalIgnoreCase) &&
                content.Contains("--color-primary", StringComparison.OrdinalIgnoreCase) &&
                !content.Contains("--color-primary-rgb", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new UpgradeAffectedItemDto
                {
                    Id = $"missing-rgb:{relativePath}",
                    Name = fileName,
                    FilePath = relativePath,
                    MatchedPattern = "Missing --color-*-rgb CSS custom properties",
                    Detail = "Custom _Layout.cshtml defines hex --color-* tokens without space-separated --color-primary-rgb / --color-accent-rgb / --color-error-rgb required by v2 Tailwind utilities.",
                });
            }

            if (string.Equals(fileName, "_OrderSummary.cshtml", StringComparison.OrdinalIgnoreCase) &&
                !content.Contains("OrderConfirmationDto", StringComparison.OrdinalIgnoreCase) &&
                (content.Contains("x-data", StringComparison.OrdinalIgnoreCase) ||
                 content.Contains("Basket", StringComparison.OrdinalIgnoreCase)))
            {
                findings.Add(new UpgradeAffectedItemDto
                {
                    Id = $"order-summary:{relativePath}",
                    Name = fileName,
                    FilePath = relativePath,
                    MatchedPattern = "Interactive basket _OrderSummary.cshtml",
                    Detail = "v2 changed _OrderSummary.cshtml to render confirmation-only (ViewData[\"Confirmation\"] as OrderConfirmationDto). Update or remove this override.",
                });
            }

            ScanLinesForPatterns(content, relativePath, fileName, CheckoutRazorPatterns, findings);
        }

        return findings;
    }

    internal static List<UpgradeAffectedItemDto> ScanEmailViewsDirectory(string emailViewsDir)
    {
        var findings = new List<UpgradeAffectedItemDto>();
        if (!Directory.Exists(emailViewsDir))
        {
            return findings;
        }

        foreach (var file in Directory.EnumerateFiles(emailViewsDir, "*.cshtml", SearchOption.AllDirectories))
        {
            if (findings.Count >= MaxFindingsPerScanner)
            {
                break;
            }

            var fileInfo = new FileInfo(file);
            if (fileInfo.Length > MaxScannedFileBytes)
            {
                continue;
            }

            var fileName = Path.GetFileName(file);
            var relativePath = "Views/Emails/" + Path.GetRelativePath(emailViewsDir, file).Replace('\\', '/');
            var content = File.ReadAllText(file);
            ScanLinesForPatterns(content, relativePath, fileName, EmailRazorPatterns, findings);
        }

        return findings;
    }

    internal static List<UpgradeAffectedItemDto> ScanCustomCheckoutScripts(string webRootPath)
    {
        var findings = new List<UpgradeAffectedItemDto>();
        if (!Directory.Exists(webRootPath))
        {
            return findings;
        }

        try
        {
            foreach (var file in EnumerateHostScripts(webRootPath))
            {
                if (findings.Count >= MaxFindingsPerScanner)
                {
                    break;
                }

                var fileInfo = new FileInfo(file);
                if (fileInfo.Length > MaxScannedFileBytes)
                {
                    continue;
                }

                var relativePath = "wwwroot/" + Path.GetRelativePath(webRootPath, file).Replace('\\', '/');
                var content = File.ReadAllText(file);
                ScanLinesForPatterns(content, relativePath, Path.GetFileName(file), CustomJsPatterns, findings);
            }
        }
        catch (Exception)
        {
            // Ignore unreadable directories inside wwwroot
        }

        return findings;
    }

    private static IEnumerable<string> EnumerateHostScripts(string rootDir)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var dir in subDirs)
            {
                var name = Path.GetFileName(dir);
                if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("umbraco", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("lib", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Merchello", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                stack.Push(dir);
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, "*.js");
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }
        }
    }

    private static void ScanLinesForPatterns(
        string content,
        string relativePath,
        string fileName,
        (string Name, Regex Pattern, string Guidance)[] patterns,
        List<UpgradeAffectedItemDto> findings)
    {
        var lines = content.Split('\n');
        var reportedForFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Length && findings.Count < MaxFindingsPerScanner; i++)
        {
            var line = lines[i];
            foreach (var (name, pattern, guidance) in patterns)
            {
                if (reportedForFile.Contains(name))
                {
                    continue;
                }

                var match = pattern.Match(line);
                if (!match.Success)
                {
                    continue;
                }

                reportedForFile.Add(name);
                findings.Add(new UpgradeAffectedItemDto
                {
                    Id = $"{relativePath}:{i + 1}:{name}",
                    Name = fileName,
                    FilePath = relativePath,
                    LineNumber = i + 1,
                    MatchedPattern = match.Value.Trim(),
                    Detail = guidance,
                });
            }
        }
    }

    private (bool HasPersistentKeys, string Summary) InspectDataProtection()
    {
        var repository = keyManagementOptions.Value.XmlRepository;
        var repoTypeName = repository?.GetType().Name ?? "None";
        var isContainer = string.Equals(
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
            "true",
            StringComparison.OrdinalIgnoreCase);

        if (repository == null || repoTypeName.Contains("Ephemeral", StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Data Protection is using '{repoTypeName}' (keys will not survive restarts).");
        }

        if (isContainer && repoTypeName.Contains("FileSystem", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Running in a container with local FileSystem Data Protection keys. Ensure keys are mounted on persistent shared storage or Azure Blob/DB.");
        }

        return (true, $"Data Protection key repository active ({repoTypeName}).");
    }

    private static string GetAssemblyVersion(System.Reflection.Assembly assembly)
    {
        var version = assembly.GetName().Version;
        return version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "unknown";
    }

    [GeneratedRegex(@"\b(x-data|x-show|x-model|x-for|x-text|x-init|alpinejs)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AlpineRazorRegex();

    [GeneratedRegex(@"/js/checkout/(index|payment|single-page-analytics)\.js|adapters/adapter-interface\.js", RegexOptions.IgnoreCase)]
    private static partial Regex RemovedCheckoutScriptRegex();

    [GeneratedRegex(@"\bMerchelloSinglePageAnalytics\b")]
    private static partial Regex LegacySinglePageAnalyticsRegex();

    [GeneratedRegex(@"Alpine\.store\s*\(\s*['""]checkout['""]\s*\)")]
    private static partial Regex LegacyAlpineStoreRegex();

    [GeneratedRegex(@"@click\.prevent")]
    private static partial Regex LegacyAlpineClickRegex();

    [GeneratedRegex(@"adapter-interface\.js", RegexOptions.IgnoreCase)]
    private static partial Regex AdapterInterfaceRegex();

    [GeneratedRegex(@"MerchelloPayment\.(getPaymentMethods|groupMethodsByProvider|initiatePayment|clearAllPaymentContainers|handleRedirectFlow|handleAdapterFlow|handleDirectFormFlow)\b")]
    private static partial Regex LegacyMerchelloPaymentMethodRegex();

    [GeneratedRegex(@"\b(Context|HttpContext)\.Request\b")]
    private static partial Regex EmailContextRequestRegex();

    [GeneratedRegex(@"\bTempData\b")]
    private static partial Regex EmailTempDataRegex();

    [GeneratedRegex(@"\.Request\.Cookies\b")]
    private static partial Regex EmailCookiesRegex();
}
