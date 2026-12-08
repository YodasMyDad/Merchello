using System.Text.RegularExpressions;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Discovers email templates from the host file system and compiled Razor Class Library views
/// based on configured view locations.
/// Enforces strict canonical containment inside configured TemplateViewLocations (.cshtml only).
/// </summary>
public partial class EmailTemplateDiscoveryService : IEmailTemplateDiscoveryService
{
    private const string BuiltInLocationMarker = "App_Plugins/Merchello/Views/Emails";

    private readonly EmailSettings _settings;
    private readonly string _contentRootPath;
    private readonly ICompiledEmailTemplateProvider? _compiledTemplateProvider;
    private readonly IEmailTopicRegistry? _topicRegistry;

    [GeneratedRegex(@"@model\s+(?:[\w.]+\.)?EmailModel<\s*(?:[\w.]+\.)?([A-Za-z_][A-Za-z0-9_]*)\s*>", RegexOptions.Compiled)]
    private static partial Regex EmailModelDirectiveRegex();

    [GeneratedRegex("([A-Z])", RegexOptions.Compiled)]
    private static partial Regex PascalCaseSplitRegex();

    public EmailTemplateDiscoveryService(
        IOptions<EmailSettings> settings,
        IHostEnvironment hostEnvironment,
        ICompiledEmailTemplateProvider? compiledTemplateProvider = null,
        IEmailTopicRegistry? topicRegistry = null)
    {
        _settings = settings.Value;
        _contentRootPath = Path.GetFullPath(hostEnvironment.ContentRootPath);
        _compiledTemplateProvider = compiledTemplateProvider;
        _topicRegistry = topicRegistry;
    }

    public IReadOnlyList<EmailTemplateInfo> GetAvailableTemplates()
    {
        var templatesByPath = new Dictionary<string, EmailTemplateInfo>(StringComparer.OrdinalIgnoreCase);

        // 1. Seed with compiled templates (built-in RCL templates and any precompiled host views)
        var compiledTemplates = _compiledTemplateProvider?.GetCompiledTemplates() ?? [];
        var builtInPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var compiled in compiledTemplates)
        {
            var normalizedPath = NormalizeRelativeTemplatePath(compiled.Path);
            if (string.IsNullOrEmpty(normalizedPath) || ShouldExcludeRelativePath(normalizedPath))
            {
                continue;
            }

            if (compiled.IsBuiltIn)
            {
                builtInPaths.Add(normalizedPath);
            }

            var compatibleTopics = ResolveCompatibleTopics(compiled.NotificationType, compiled.ModelTypeName);

            // Host compiled templates override built-in templates when both exist
            if (templatesByPath.TryGetValue(normalizedPath, out var existing))
            {
                if (!compiled.IsBuiltIn && existing.Source == "BuiltIn")
                {
                    existing.FullPath = compiled.VirtualPath;
                    existing.Source = "SiteOverride";
                    existing.IsHostOverride = true;
                    if (!string.IsNullOrWhiteSpace(compiled.ModelTypeName))
                    {
                        existing.ModelTypeName = compiled.ModelTypeName;
                        existing.CompatibleTopics = compatibleTopics;
                    }
                }
                continue;
            }

            templatesByPath[normalizedPath] = new EmailTemplateInfo
            {
                Path = normalizedPath,
                FullPath = compiled.VirtualPath,
                DisplayName = FormatDisplayName(Path.GetFileNameWithoutExtension(normalizedPath)),
                LastModified = DateTime.MinValue,
                Source = compiled.IsBuiltIn ? "BuiltIn" : "SiteCustom",
                IsHostOverride = false,
                ModelTypeName = compiled.ModelTypeName,
                CompatibleTopics = compatibleTopics
            };
        }

        // 2. Scan physical directories in configured TemplateViewLocations order (host site first, built-in second)
        foreach (var location in _settings.TemplateViewLocations)
        {
            var directory = GetTemplateDirectory(location);
            if (directory == null || !Directory.Exists(directory))
            {
                continue;
            }

            var isBuiltInLocation = IsBuiltInLocationPattern(location);

            try
            {
                var files = Directory.GetFiles(directory, "*.cshtml", SearchOption.AllDirectories);
                foreach (var file in files)
                {
                    var relativePath = Path.GetRelativePath(directory, file).Replace('\\', '/');
                    if (ShouldExcludeRelativePath(relativePath))
                    {
                        continue;
                    }

                    var fileInfo = new FileInfo(file);
                    var parsedModelTypeName = TryReadModelTypeNameFromFile(file);
                    var parsedCompatibleTopics = ResolveCompatibleTopics(null, parsedModelTypeName);

                    if (isBuiltInLocation)
                    {
                        builtInPaths.Add(relativePath);
                    }

                    if (templatesByPath.TryGetValue(relativePath, out var existing))
                    {
                        if (!isBuiltInLocation && (builtInPaths.Contains(relativePath) || existing.Source == "BuiltIn"))
                        {
                            existing.FullPath = file;
                            existing.LastModified = fileInfo.LastWriteTimeUtc;
                            existing.Source = "SiteOverride";
                            existing.IsHostOverride = true;
                            if (!string.IsNullOrWhiteSpace(parsedModelTypeName))
                            {
                                existing.ModelTypeName = parsedModelTypeName;
                                existing.CompatibleTopics = parsedCompatibleTopics;
                            }
                        }
                        else if (existing.LastModified == DateTime.MinValue)
                        {
                            existing.FullPath = file;
                            existing.LastModified = fileInfo.LastWriteTimeUtc;
                            if (string.IsNullOrWhiteSpace(existing.ModelTypeName) && !string.IsNullOrWhiteSpace(parsedModelTypeName))
                            {
                                existing.ModelTypeName = parsedModelTypeName;
                                existing.CompatibleTopics = parsedCompatibleTopics;
                            }
                        }

                        continue;
                    }

                    templatesByPath[relativePath] = new EmailTemplateInfo
                    {
                        Path = relativePath,
                        FullPath = file,
                        DisplayName = FormatDisplayName(Path.GetFileNameWithoutExtension(relativePath)),
                        LastModified = fileInfo.LastWriteTimeUtc,
                        Source = isBuiltInLocation ? "BuiltIn" : "SiteCustom",
                        IsHostOverride = false,
                        ModelTypeName = parsedModelTypeName,
                        CompatibleTopics = parsedCompatibleTopics
                    };
                }
            }
            catch
            {
                // Directory access issues - skip this location
            }
        }

        return templatesByPath.Values
            .OrderBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool TemplateExists(string templatePath)
    {
        if (GetFullPath(templatePath) != null)
        {
            return true;
        }

        return FindCompiledTemplate(templatePath) != null;
    }

    public EmailTemplateInfo? GetTemplate(string templatePath)
    {
        var fullPath = GetFullPath(templatePath);
        if (fullPath != null && File.Exists(fullPath))
        {
            var fileInfo = new FileInfo(fullPath);
            var normalized = TryExtractRelativePathFromPhysical(fullPath) ?? NormalizeRelativeTemplatePath(templatePath);
            var compiledMatch = FindCompiledTemplate(normalized);
            var isHostFile = !fullPath.Replace('\\', '/').Contains($"/{BuiltInLocationMarker}/", StringComparison.OrdinalIgnoreCase);
            var isOverride = isHostFile && compiledMatch is { IsBuiltIn: true };

            var modelTypeName = TryReadModelTypeNameFromFile(fullPath) ?? compiledMatch?.ModelTypeName;
            var compatibleTopics = ResolveCompatibleTopics(
                string.IsNullOrWhiteSpace(modelTypeName) ? compiledMatch?.NotificationType : null,
                modelTypeName);

            return new EmailTemplateInfo
            {
                Path = templatePath,
                FullPath = fullPath,
                DisplayName = FormatDisplayName(Path.GetFileNameWithoutExtension(fullPath)),
                LastModified = fileInfo.LastWriteTimeUtc,
                Source = isOverride ? "SiteOverride" : (isHostFile ? "SiteCustom" : "BuiltIn"),
                IsHostOverride = isOverride,
                ModelTypeName = modelTypeName,
                CompatibleTopics = compatibleTopics
            };
        }

        var compiled = FindCompiledTemplate(templatePath);
        if (compiled == null)
        {
            return null;
        }

        return new EmailTemplateInfo
        {
            Path = compiled.Path,
            FullPath = compiled.VirtualPath,
            DisplayName = FormatDisplayName(Path.GetFileNameWithoutExtension(compiled.Path)),
            LastModified = DateTime.MinValue,
            Source = compiled.IsBuiltIn ? "BuiltIn" : "SiteCustom",
            IsHostOverride = false,
            ModelTypeName = compiled.ModelTypeName,
            CompatibleTopics = ResolveCompatibleTopics(compiled.NotificationType, compiled.ModelTypeName)
        };
    }

    public string? GetFullPath(string templatePath)
    {
        if (!TryValidateTemplatePath(templatePath, out var trimmed, out var segments))
        {
            return null;
        }

        var allowedDirectories = GetAllowedTemplateDirectories();
        if (allowedDirectories.Count == 0)
        {
            return null;
        }

        // App-relative virtual paths (e.g., "/Views/Emails/OrderConfirmation.cshtml" or "~/Views/Emails/...")
        // are ONLY permitted if their canonical filesystem path is strictly inside a configured template directory.
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith('/'))
        {
            var virtualRelative = trimmed
                .TrimStart('~')
                .TrimStart('/')
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);

            if (!virtualRelative.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase))
            {
                virtualRelative += ".cshtml";
            }

            var candidate = Path.GetFullPath(Path.Combine(_contentRootPath, virtualRelative));
            if (IsStrictlyInsideAnyDirectory(candidate, allowedDirectories) && File.Exists(candidate))
            {
                return candidate;
            }

            return null;
        }

        // Reject OS-rooted filesystem paths (e.g., C:\..., \etc\...)
        if (Path.IsPathRooted(trimmed) || trimmed.StartsWith('\\'))
        {
            return null;
        }

        var normalizedRelative = string.Join(Path.DirectorySeparatorChar, segments);
        if (!normalizedRelative.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase))
        {
            normalizedRelative += ".cshtml";
        }

        foreach (var allowedDir in allowedDirectories)
        {
            var candidate = Path.GetFullPath(Path.Combine(allowedDir, normalizedRelative));
            if (IsStrictlyInsideDirectory(candidate, allowedDir) &&
                candidate.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private CompiledEmailTemplateDescriptor? FindCompiledTemplate(string templatePath)
    {
        if (_compiledTemplateProvider == null)
        {
            return null;
        }

        if (!TryValidateTemplatePath(templatePath, out var trimmed, out var segments))
        {
            return null;
        }

        // Reject OS-rooted filesystem paths
        if (!trimmed.StartsWith("~/", StringComparison.Ordinal) &&
            !trimmed.StartsWith('/') &&
            (Path.IsPathRooted(trimmed) || trimmed.StartsWith('\\')))
        {
            return null;
        }

        var compiled = _compiledTemplateProvider.GetCompiledTemplates();
        if (compiled.Count == 0)
        {
            return null;
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith('/'))
        {
            var normalizedVirtual = "/" + string.Join('/', segments);
            if (!normalizedVirtual.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase))
            {
                normalizedVirtual += ".cshtml";
            }

            return compiled.FirstOrDefault(c =>
                string.Equals(c.VirtualPath, normalizedVirtual, StringComparison.OrdinalIgnoreCase));
        }

        var normalizedRelative = string.Join('/', segments);
        if (!normalizedRelative.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase))
        {
            normalizedRelative += ".cshtml";
        }

        // Prefer host compiled template over built-in if both exist
        return compiled
            .OrderBy(c => c.IsBuiltIn)
            .FirstOrDefault(c => string.Equals(c.Path, normalizedRelative, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryValidateTemplatePath(string? templatePath, out string trimmed, out string[] segments)
    {
        trimmed = string.Empty;
        segments = [];

        if (string.IsNullOrWhiteSpace(templatePath))
        {
            return false;
        }

        trimmed = templatePath.Trim();

        // Reject null bytes, drive/colon prefixes, UNC prefixes, and traversal segments
        if (trimmed.Contains('\0') ||
            trimmed.Contains(':') ||
            trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        segments = trimmed.TrimStart('~').Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return false;
        }

        // Only .cshtml templates (or extensionless template names) are permitted
        var extension = Path.GetExtension(trimmed);
        if (!string.IsNullOrEmpty(extension) && !string.Equals(extension, ".cshtml", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private List<string> ResolveCompatibleTopics(Type? notificationType, string? modelTypeName)
    {
        if (_topicRegistry == null)
        {
            return [];
        }

        if (notificationType != null)
        {
            return _topicRegistry.GetAllTopics()
                .Where(t => t.NotificationType == notificationType ||
                            notificationType.IsAssignableFrom(t.NotificationType))
                .Select(t => t.Topic)
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(modelTypeName))
        {
            return _topicRegistry.GetAllTopics()
                .Where(t => string.Equals(t.NotificationType.Name, modelTypeName, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Topic)
                .ToList();
        }

        return [];
    }

    private static string? TryReadModelTypeNameFromFile(string fullPath)
    {
        try
        {
            using var reader = new StreamReader(fullPath);
            for (var i = 0; i < 30 && !reader.EndOfStream; i++)
            {
                var line = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var match = EmailModelDirectiveRegex().Match(line);
                if (match.Success)
                {
                    return match.Groups[1].Value;
                }
            }
        }
        catch
        {
            // Ignore read failures; compatibility metadata is advisory
        }

        return null;
    }

    private string? TryExtractRelativePathFromPhysical(string fullPath)
    {
        foreach (var dir in GetAllowedTemplateDirectories())
        {
            if (IsStrictlyInsideDirectory(fullPath, dir))
            {
                return Path.GetRelativePath(dir, fullPath).Replace('\\', '/');
            }
        }

        return null;
    }

    private static string NormalizeRelativeTemplatePath(string path) =>
        path.Trim().Replace('\\', '/').TrimStart('/');

    private static bool ShouldExcludeRelativePath(string relativePath)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        var fileName = segments[^1];
        if (fileName.StartsWith('_'))
        {
            return true;
        }

        return segments.Take(segments.Length - 1)
            .Any(s => string.Equals(s, "Shared", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBuiltInLocationPattern(string locationPattern)
    {
        var normalized = locationPattern.Replace('\\', '/');
        return normalized.Contains(BuiltInLocationMarker, StringComparison.OrdinalIgnoreCase);
    }

    private List<string> GetAllowedTemplateDirectories()
    {
        var dirs = new List<string>();
        foreach (var location in _settings.TemplateViewLocations)
        {
            var dir = GetTemplateDirectory(location);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                dirs.Add(Path.GetFullPath(dir));
            }
        }

        return dirs;
    }

    private static bool IsStrictlyInsideAnyDirectory(string candidateFullPath, List<string> allowedDirectories) =>
        allowedDirectories.Any(dir => IsStrictlyInsideDirectory(candidateFullPath, dir));

    private static bool IsStrictlyInsideDirectory(string candidateFullPath, string directoryFullPath)
    {
        var normalizedDir = directoryFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dirPrefix = normalizedDir + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return candidateFullPath.StartsWith(dirPrefix, comparison) &&
               candidateFullPath.Length > dirPrefix.Length;
    }

    private string? GetTemplateDirectory(string locationPattern)
    {
        if (string.IsNullOrWhiteSpace(locationPattern))
            return null;

        // Remove format placeholder and extension to get directory
        var directory = locationPattern
            .Replace("{0}.cshtml", "")
            .Replace("{0}", "")
            .Replace("~", "")
            .TrimStart('/', '\\')
            .TrimEnd('/', '\\')
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

        if (string.IsNullOrWhiteSpace(directory))
            return null;

        var fullPath = Path.GetFullPath(Path.Combine(_contentRootPath, directory));
        if (!IsStrictlyInsideDirectory(fullPath, _contentRootPath))
            return null;

        return fullPath;
    }

    private static string FormatDisplayName(string fileName)
    {
        // Convert camelCase/PascalCase to readable format
        var result = PascalCaseSplitRegex().Replace(fileName, " $1").Trim();
        return result.Length > 0 ? char.ToUpperInvariant(result[0]) + result[1..] : result;
    }
}
