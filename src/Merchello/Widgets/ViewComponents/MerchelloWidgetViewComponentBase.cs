using System.Globalization;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Widgets.ViewComponents;

/// <summary>
/// Shared base class for Merchello RCL Razor widget ViewComponents.
/// Resolves site-level Razor overrides in <c>~/Views/Shared/Merchello/Widgets/{Name}.cshtml</c>
/// before falling back to the package defaults in <c>/App_Plugins/Merchello/Views/Widgets/{Name}.cshtml</c>.
/// </summary>
public abstract class MerchelloWidgetViewComponentBase(
    ICompositeViewEngine? viewEngine = null,
    IStoreContext? storeContext = null) : ViewComponent
{
    private const string HostOverrideFolder = "/Views/Shared/Merchello/Widgets";
    private const string PackageDefaultFolder = "/App_Plugins/Merchello/Views/Widgets";

    protected string ResolveWidgetViewPath(string defaultWidgetName, string? customViewName = null)
    {
        var engine = viewEngine ?? HttpContext?.RequestServices?.GetService<ICompositeViewEngine>();

        if (!string.IsNullOrWhiteSpace(customViewName))
        {
            var trimmed = customViewName.Trim();
            if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith('/'))
            {
                return trimmed;
            }

            var cleanCustom = trimmed.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)
                ? trimmed[..^7]
                : trimmed;

            var hostCustom = $"{HostOverrideFolder}/{cleanCustom}.cshtml";
            if (ViewExists(engine, hostCustom))
            {
                return hostCustom;
            }

            var packageCustom = $"{PackageDefaultFolder}/{cleanCustom}.cshtml";
            if (ViewExists(engine, packageCustom))
            {
                return packageCustom;
            }

            return trimmed;
        }

        var hostOverride = $"{HostOverrideFolder}/{defaultWidgetName}.cshtml";
        if (ViewExists(engine, hostOverride))
        {
            return hostOverride;
        }

        var standardVcOverride = $"/Views/Shared/Components/Merchello{defaultWidgetName}/Default.cshtml";
        if (ViewExists(engine, standardVcOverride))
        {
            return standardVcOverride;
        }

        return $"{PackageDefaultFolder}/{defaultWidgetName}.cshtml";
    }

    protected IStoreContext? StoreContext => storeContext;

    protected Guid? ResolveStoreId() =>
        storeContext is { CurrentStoreId: var id } && id != Guid.Empty ? id : null;

    protected string? ResolveStoreKey(string? explicitStoreKey = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitStoreKey))
        {
            return explicitStoreKey.Trim();
        }

        return !string.IsNullOrWhiteSpace(storeContext?.CurrentStoreKey)
            ? storeContext.CurrentStoreKey
            : null;
    }

    protected string? ResolveCulture(string? explicitCulture = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitCulture))
        {
            return explicitCulture.Trim();
        }

        var current = CultureInfo.CurrentUICulture.Name;
        return !string.IsNullOrWhiteSpace(current) ? current : null;
    }

    protected string ResolvePathPrefix(string? explicitPathPrefix = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPathPrefix))
        {
            return StoreRoutingHelper.NormalizePathPrefix(explicitPathPrefix);
        }

        if (HttpContext != null)
        {
            var stashed = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
            if (!string.IsNullOrEmpty(stashed))
            {
                return stashed;
            }
        }

        return string.Empty;
    }

    protected string ResolveCheckoutUrl(string? explicitCheckoutUrl = null, string? pathPrefix = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitCheckoutUrl))
        {
            return explicitCheckoutUrl.Trim();
        }

        var prefix = ResolvePathPrefix(pathPrefix);
        return string.IsNullOrEmpty(prefix) ? "/checkout" : $"{prefix}/checkout";
    }

    protected static string BuildProductUrl(string? pathPrefix, string? rootUrl, string? variantUrl = null, Guid? fallbackProductId = null)
    {
        var prefix = StoreRoutingHelper.NormalizePathPrefix(pathPrefix);

        if (string.IsNullOrWhiteSpace(rootUrl))
        {
            var fallbackSlug = fallbackProductId.HasValue && fallbackProductId.Value != Guid.Empty
                ? $"/products/{fallbackProductId.Value}"
                : "/";
            return string.IsNullOrEmpty(prefix) ? fallbackSlug : $"{prefix}{fallbackSlug}";
        }

        var cleanRoot = rootUrl.Trim('/');
        var cleanVariant = variantUrl?.Trim('/');
        var slugPath = !string.IsNullOrEmpty(cleanVariant)
            ? $"/{cleanRoot}/{cleanVariant}"
            : $"/{cleanRoot}";

        return string.IsNullOrEmpty(prefix) ? slugPath : $"{prefix}{slugPath}";
    }

    protected CancellationToken RequestAborted => HttpContext?.RequestAborted ?? CancellationToken.None;

    private static bool ViewExists(ICompositeViewEngine? engine, string viewPath)
    {
        if (engine == null)
        {
            return false;
        }

        return engine.GetView(executingFilePath: null, viewPath: viewPath, isMainPage: false).Success;
    }
}
