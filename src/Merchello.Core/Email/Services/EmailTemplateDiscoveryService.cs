using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Discovers email templates from the file system based on configured view locations.
/// Enforces strict canonical containment inside configured TemplateViewLocations (.cshtml only).
/// </summary>
public class EmailTemplateDiscoveryService : IEmailTemplateDiscoveryService
{
    private readonly EmailSettings _settings;
    private readonly string _contentRootPath;

    public EmailTemplateDiscoveryService(
        IOptions<EmailSettings> settings,
        IHostEnvironment hostEnvironment)
    {
        _settings = settings.Value;
        _contentRootPath = Path.GetFullPath(hostEnvironment.ContentRootPath);
    }

    public IReadOnlyList<EmailTemplateInfo> GetAvailableTemplates()
    {
        var templates = new List<EmailTemplateInfo>();

        foreach (var location in _settings.TemplateViewLocations)
        {
            var directory = GetTemplateDirectory(location);
            if (directory == null || !Directory.Exists(directory))
                continue;

            try
            {
                var files = Directory.GetFiles(directory, "*.cshtml", SearchOption.TopDirectoryOnly);
                foreach (var file in files)
                {
                    var fileName = Path.GetFileName(file);
                    var fileInfo = new FileInfo(file);

                    templates.Add(new EmailTemplateInfo
                    {
                        Path = fileName,
                        FullPath = file,
                        DisplayName = FormatDisplayName(Path.GetFileNameWithoutExtension(fileName)),
                        LastModified = fileInfo.LastWriteTimeUtc
                    });
                }
            }
            catch
            {
                // Directory access issues - skip this location
            }
        }

        return templates
            .DistinctBy(t => t.Path)
            .OrderBy(t => t.DisplayName)
            .ToList();
    }

    public bool TemplateExists(string templatePath)
    {
        return GetFullPath(templatePath) != null;
    }

    public EmailTemplateInfo? GetTemplate(string templatePath)
    {
        var fullPath = GetFullPath(templatePath);
        if (fullPath == null || !File.Exists(fullPath))
            return null;

        var fileInfo = new FileInfo(fullPath);
        return new EmailTemplateInfo
        {
            Path = templatePath,
            FullPath = fullPath,
            DisplayName = FormatDisplayName(Path.GetFileNameWithoutExtension(fullPath)),
            LastModified = fileInfo.LastWriteTimeUtc
        };
    }

    public string? GetFullPath(string templatePath)
    {
        if (string.IsNullOrWhiteSpace(templatePath))
            return null;

        var trimmed = templatePath.Trim();

        // Reject null bytes, drive/colon prefixes, UNC prefixes, and traversal segments
        if (trimmed.Contains('\0') ||
            trimmed.Contains(':') ||
            trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return null;
        }

        // Only .cshtml templates (or extensionless template names) are permitted
        var extension = Path.GetExtension(trimmed);
        if (!string.IsNullOrEmpty(extension) && !string.Equals(extension, ".cshtml", StringComparison.OrdinalIgnoreCase))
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

        var normalizedRelative = trimmed
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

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
        var result = System.Text.RegularExpressions.Regex.Replace(fileName, "([A-Z])", " $1").Trim();
        return result.Length > 0 ? char.ToUpperInvariant(result[0]) + result[1..] : result;
    }
}
