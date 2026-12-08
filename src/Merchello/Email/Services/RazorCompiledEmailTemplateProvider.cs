using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Razor.Compilation;
using Microsoft.AspNetCore.Razor.Hosting;
using Microsoft.Extensions.Options;

namespace Merchello.Email.Services;

/// <summary>
/// Discovers compiled Razor email views from ASP.NET Core <see cref="ApplicationPartManager"/>
/// (including built-in views embedded in the Merchello Razor Class Library).
/// </summary>
public class RazorCompiledEmailTemplateProvider(
    ApplicationPartManager partManager,
    IOptions<EmailSettings> emailSettings) : ICompiledEmailTemplateProvider
{
    private const string BuiltInVirtualPrefix = "/App_Plugins/Merchello/Views/Emails/";

    private readonly EmailSettings _settings = emailSettings.Value;
    private IReadOnlyList<CompiledEmailTemplateDescriptor>? _cached;

    public IReadOnlyList<CompiledEmailTemplateDescriptor> GetCompiledTemplates()
    {
        if (_cached != null)
        {
            return _cached;
        }

        var feature = new ViewsFeature();
        partManager.PopulateFeature(feature);

        var allowedPrefixes = GetAllowedVirtualPrefixes();
        var results = new List<CompiledEmailTemplateDescriptor>();
        var seenVirtualPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddCompiledView(string? rawPath, Type? viewType)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return;
            }

            var virtualPath = rawPath.Replace('\\', '/');
            if (!virtualPath.StartsWith('/'))
            {
                virtualPath = "/" + virtualPath;
            }

            if (!virtualPath.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) ||
                !seenVirtualPaths.Add(virtualPath))
            {
                return;
            }

            var matchedPrefix = allowedPrefixes.FirstOrDefault(p =>
                virtualPath.StartsWith(p, StringComparison.OrdinalIgnoreCase) &&
                virtualPath.Length > p.Length);

            if (matchedPrefix == null)
            {
                return;
            }

            var relativePath = virtualPath[matchedPrefix.Length..];
            if (ShouldExcludeTemplatePath(relativePath))
            {
                return;
            }

            var notificationType = ExtractNotificationType(viewType);

            results.Add(new CompiledEmailTemplateDescriptor
            {
                Path = relativePath,
                VirtualPath = virtualPath,
                IsBuiltIn = matchedPrefix.Equals(BuiltInVirtualPrefix, StringComparison.OrdinalIgnoreCase),
                NotificationType = notificationType,
                ModelTypeName = notificationType?.Name
            });
        }

        foreach (var descriptor in feature.ViewDescriptors)
        {
            TryAddCompiledView(descriptor.RelativePath, descriptor.Type);
        }

        // Also inspect the compiled Razor items in the Merchello RCL assembly directly so built-in
        // templates remain discoverable even in minimal/test hosts without MVC ViewsFeatureProvider.
        var compiledItemLoader = new RazorCompiledItemLoader();
        foreach (var item in compiledItemLoader.LoadItems(typeof(RazorCompiledEmailTemplateProvider).Assembly))
        {
            TryAddCompiledView(item.Identifier, item.Type);
        }

        _cached = results;
        return _cached;
    }

    private List<string> GetAllowedVirtualPrefixes()
    {
        var prefixes = new List<string>();
        foreach (var location in _settings.TemplateViewLocations)
        {
            if (string.IsNullOrWhiteSpace(location))
            {
                continue;
            }

            var basePath = location
                .Replace("{0}.cshtml", "")
                .Replace("{0}", "")
                .Trim()
                .TrimStart('~')
                .Replace('\\', '/')
                .Trim('/');

            if (string.IsNullOrWhiteSpace(basePath))
            {
                continue;
            }

            var segments = basePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s is "." or ".."))
            {
                continue;
            }

            prefixes.Add($"/{string.Join('/', segments)}/");
        }

        return prefixes;
    }

    private static bool ShouldExcludeTemplatePath(string relativePath)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        // Exclude layouts/imports (_*.cshtml) and shared partials (Shared/*)
        var fileName = segments[^1];
        if (fileName.StartsWith('_'))
        {
            return true;
        }

        return segments.Take(segments.Length - 1)
            .Any(s => string.Equals(s, "Shared", StringComparison.OrdinalIgnoreCase));
    }

    private static Type? ExtractNotificationType(Type? compiledPageType)
    {
        var current = compiledPageType;
        while (current != null && current != typeof(object))
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(RazorPage<>))
            {
                var modelType = current.GetGenericArguments()[0];
                if (modelType.IsGenericType && modelType.GetGenericTypeDefinition() == typeof(EmailModel<>))
                {
                    return modelType.GetGenericArguments()[0];
                }

                return null;
            }

            current = current.BaseType;
        }

        return null;
    }
}
