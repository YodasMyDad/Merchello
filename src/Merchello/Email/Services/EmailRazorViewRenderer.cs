using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Merchello.Core.Email;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Email.Services;

/// <summary>
/// Renders Razor views to strings for email templates.
/// Enforces strict template containment within configured TemplateViewLocations,
/// renders in an isolated DefaultHttpContext, and fails closed on MJML compilation errors.
/// </summary>
public class EmailRazorViewRenderer(
    IHttpContextAccessor httpContextAccessor,
    IModelMetadataProvider modelMetadataProvider,
    ITempDataDictionaryFactory tempDataDictionaryFactory,
    IServiceProvider serviceProvider,
    IOptions<EmailSettings> emailSettings,
    IMjmlCompiler mjmlCompiler,
    ILogger<EmailRazorViewRenderer> logger) : IEmailTemplateRenderer
{
    private readonly EmailSettings _settings = emailSettings.Value;
    private static readonly ITempDataProvider InMemoryTempDataProviderInstance = new InMemoryTempDataProvider();

    // Retained for constructor compatibility with existing DI/tests
    private readonly IHttpContextAccessor _httpContextAccessor = httpContextAccessor;
    private readonly ITempDataDictionaryFactory _tempDataDictionaryFactory = tempDataDictionaryFactory;

    public async Task<string> RenderAsync(string viewPath, object model, CancellationToken ct = default)
    {
        var (html, _) = await RenderWithWarningsAsync(viewPath, model, ct);
        return html;
    }

    public async Task<(string Html, IReadOnlyList<string> Warnings)> RenderWithWarningsAsync(
        string viewPath,
        object model,
        CancellationToken ct = default)
    {
        // Always render in an isolated DefaultHttpContext so live request RouteData and TempData are never mutated
        var httpContext = CreateIsolatedHttpContext();
        if (httpContext.RequestServices.GetService<IMerchelloStoreSettingsService>() is { } storeSettingsService)
        {
            try
            {
                httpContext.Items[MjmlHelper.RuntimeSettingsItemKey] =
                    await storeSettingsService.GetRuntimeSettingsAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Failed to preload DB-backed store runtime settings for email Razor rendering.");
            }
        }

        var razorViewEngine = httpContext.RequestServices.GetRequiredService<IRazorViewEngine>();

        // Try to find the view strictly within configured template locations
        var fullViewPath = ResolveViewPath(viewPath, razorViewEngine);
        if (fullViewPath == null)
        {
            logger.LogError("Email template not found or outside allowed locations: {ViewPath}. Allowed locations: {Locations}",
                viewPath, string.Join(", ", _settings.TemplateViewLocations));
            throw new FileNotFoundException($"Email template not found: {viewPath}");
        }

        var viewResult = razorViewEngine.GetView(null, fullViewPath, false);
        if (viewResult.View == null)
        {
            logger.LogError("Failed to get view for path: {ViewPath}", fullViewPath);
            throw new InvalidOperationException($"Failed to load email template: {fullViewPath}");
        }

        var viewData = new ViewDataDictionary(modelMetadataProvider, new ModelStateDictionary())
        {
            Model = model
        };

        var tempData = new TempDataDictionary(httpContext, InMemoryTempDataProviderInstance);
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());

        await using var writer = new StringWriter();
        var viewContext = new ViewContext(
            actionContext,
            viewResult.View,
            viewData,
            tempData,
            writer,
            new HtmlHelperOptions());

        await viewResult.View.RenderAsync(viewContext);
        var renderedContent = writer.ToString();

        // If the rendered content is MJML, compile it to responsive HTML — fail closed on error so raw <mjml> is never emailed
        if (mjmlCompiler.IsMjml(renderedContent))
        {
            logger.LogDebug("Compiling MJML template: {ViewPath}", viewPath);
            var result = mjmlCompiler.Compile(renderedContent);

            if (!result.Success)
            {
                var errors = string.Join("; ", (IEnumerable<string>)result.Errors);
                logger.LogError("MJML compilation failed for {ViewPath}: {Errors}", viewPath, errors);
                throw new InvalidOperationException($"MJML compilation failed for '{viewPath}': {errors}");
            }

            return (result.Html, result.Errors);
        }

        return (renderedContent, []);
    }

    public bool ViewExists(string viewPath)
    {
        var httpContext = CreateIsolatedHttpContext();
        var razorViewEngine = httpContext.RequestServices.GetRequiredService<IRazorViewEngine>();
        return ResolveViewPath(viewPath, razorViewEngine) != null;
    }

    /// <summary>
    /// Resolves the view path strictly within configured TemplateViewLocations (.cshtml only).
    /// Blocks traversal segments ("..", "."), backslashes, drive prefixes, and paths outside configured locations.
    /// </summary>
    private string? ResolveViewPath(string viewPath, IRazorViewEngine razorViewEngine)
    {
        if (string.IsNullOrWhiteSpace(viewPath))
            return null;

        var trimmed = viewPath.Trim();

        // Reject null bytes, drive prefixes, backslashes, UNC/double-slash paths, and traversal segments
        if (trimmed.Contains('\0') ||
            trimmed.Contains(':') ||
            trimmed.Contains('\\') ||
            trimmed.Contains("//", StringComparison.Ordinal))
        {
            return null;
        }

        var segments = trimmed.TrimStart('~').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return null;
        }

        // Only .cshtml (or extensionless view name) permitted
        var extension = Path.GetExtension(trimmed);
        if (!string.IsNullOrEmpty(extension) && !string.Equals(extension, ".cshtml", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var allowedBasePrefixes = GetAllowedVirtualBasePrefixes();
        if (allowedBasePrefixes.Count == 0)
        {
            return null;
        }

        // Virtual root path (e.g., "/Views/Emails/OrderConfirmation.cshtml" or "~/Views/Emails/OrderConfirmation.cshtml")
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith('/'))
        {
            var normalizedVirtualPath = "/" + string.Join('/', segments);
            if (!normalizedVirtualPath.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase))
            {
                normalizedVirtualPath += ".cshtml";
            }

            if (!IsWithinAllowedVirtualPrefixes(normalizedVirtualPath, allowedBasePrefixes))
            {
                return null;
            }

            var result = razorViewEngine.GetView(null, normalizedVirtualPath, false);
            return result.View != null ? normalizedVirtualPath : null;
        }

        // Relative view path (e.g., "OrderConfirmation.cshtml", "OrderConfirmation", or "Sub/OrderConfirmation.cshtml")
        var relativeVirtualPath = string.Join('/', segments);
        if (!relativeVirtualPath.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase))
        {
            relativeVirtualPath += ".cshtml";
        }

        foreach (var basePrefix in allowedBasePrefixes)
        {
            var fullPath = $"{basePrefix}{relativeVirtualPath}";
            if (!IsWithinAllowedVirtualPrefixes(fullPath, allowedBasePrefixes))
            {
                continue;
            }

            var result = razorViewEngine.GetView(null, fullPath, false);
            if (result.View != null)
            {
                return fullPath;
            }
        }

        return null;
    }

    private List<string> GetAllowedVirtualBasePrefixes()
    {
        var prefixes = new List<string>();
        foreach (var location in _settings.TemplateViewLocations)
        {
            if (string.IsNullOrWhiteSpace(location))
                continue;

            var basePath = location
                .Replace("{0}.cshtml", "")
                .Replace("{0}", "")
                .Trim()
                .TrimStart('~')
                .Replace('\\', '/')
                .Trim('/');

            if (string.IsNullOrWhiteSpace(basePath))
                continue;

            var baseSegments = basePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (baseSegments.Any(s => s is "." or ".."))
                continue;

            prefixes.Add($"/{string.Join('/', baseSegments)}/");
        }

        return prefixes;
    }

    private static bool IsWithinAllowedVirtualPrefixes(string normalizedVirtualPath, List<string> allowedBasePrefixes) =>
        allowedBasePrefixes.Any(prefix =>
            normalizedVirtualPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            normalizedVirtualPath.Length > prefix.Length);

    private HttpContext CreateIsolatedHttpContext()
    {
        _ = _httpContextAccessor;
        _ = _tempDataDictionaryFactory;
        return new DefaultHttpContext
        {
            RequestServices = serviceProvider
        };
    }

    private sealed class InMemoryTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object?> LoadTempData(HttpContext context) =>
            new Dictionary<string, object?>();

        public void SaveTempData(HttpContext context, IDictionary<string, object?> values)
        {
            // Intentionally no-op: email rendering must never persist cookies or session state
        }
    }
}
