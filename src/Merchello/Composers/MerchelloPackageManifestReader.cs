using System.Reflection;
using Umbraco.Cms.Core.Manifest;
using Umbraco.Cms.Infrastructure.Manifest;

namespace Merchello.Composers;

/// <summary>
/// Dynamically supplies Merchello's Umbraco Backoffice package manifest with the installed
/// assembly/NuGet version so Umbraco's <c>cacheBuster</c> (<c>?umb__rnd=&lt;version&gt;</c>)
/// automatically invalidates cached Backoffice bundles across upgrades (including v1 to v2).
/// </summary>
public sealed class MerchelloPackageManifestReader : IPackageManifestReader
{
    public Task<IEnumerable<PackageManifest>> ReadPackageManifestsAsync()
    {
        var version = ResolvePackageVersion(typeof(MerchelloPackageManifestReader).Assembly);

        var manifest = new PackageManifest
        {
            Id = "Merchello",
            Name = "Merchello",
            Version = version,
            AllowPublicAccess = false,
            AllowTelemetry = true,
            Extensions =
            [
                new
                {
                    name = "Merchello Bundle",
                    alias = "Merchello.Bundle",
                    type = "bundle",
                    js = "/App_Plugins/Merchello/merchello.js"
                }
            ]
        };

        return Task.FromResult<IEnumerable<PackageManifest>>([manifest]);
    }

    internal static string ResolvePackageVersion(Assembly assembly)
    {
        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var plusIndex = informationalVersion.IndexOf('+');
            var cleanSemVer = (plusIndex >= 0
                ? informationalVersion[..plusIndex]
                : informationalVersion).Trim();

            if (!string.IsNullOrWhiteSpace(cleanSemVer) &&
                !string.Equals(cleanSemVer, "0.0.0", StringComparison.Ordinal))
            {
                return cleanSemVer;
            }
        }

        var assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion is not null &&
            (assemblyVersion.Major > 0 || assemblyVersion.Minor > 0 || assemblyVersion.Build > 0))
        {
            var build = assemblyVersion.Build >= 0 ? assemblyVersion.Build : 0;
            return $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{build}";
        }

        return "4.7.0";
    }
}
