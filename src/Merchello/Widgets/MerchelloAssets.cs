namespace Merchello.Widgets;

/// <summary>
/// URLs of the scripts and styles in the package. Their file names never change, so the version in the URL makes a browser
/// or CDN load the new file after an upgrade.
/// </summary>
public static class MerchelloAssets
{
    private const string Root = "/App_Plugins/Merchello/";

    /// <summary>The version that all asset URLs carry as <c>?v=</c>.</summary>
    public static string Version { get; } = typeof(MerchelloAssets).Assembly.GetName().Version?.ToString() ?? "1";

    /// <summary>Adds the version to a URL of the package. Any other URL, and one that has a query already, stays as it is.</summary>
    public static string WithVersion(string url) =>
        url.StartsWith(Root, StringComparison.OrdinalIgnoreCase) && !url.Contains('?') && !url.Contains('#')
            ? $"{url}?v={Version}"
            : url;
}
