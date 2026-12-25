using System.Text.RegularExpressions;
using Merchello.Widgets;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront;

/// <summary>File names of the package never change, so without a version in the URL a browser can keep the old file after an upgrade.</summary>
public partial class MerchelloAssetsTests
{
    [Theory]
    [InlineData("/App_Plugins/Merchello/js/storefront/widgets.js", true)]
    [InlineData("/App_Plugins/Merchello/js/storefront/widgets.js?v=mine", false)]
    [InlineData("/App_Plugins/MerchelloExtras/widgets.js", false)]
    [InlineData("/js/shop.js", false)]
    [InlineData("https://cdn.example/App_Plugins/Merchello/js/storefront/widgets.js", false)]
    public void OnlyFilesOfThePackage_GetTheVersion(string url, bool isVersioned) =>
        MerchelloAssets.WithVersion(url).ShouldBe(isVersioned ? $"{url}?v={MerchelloAssets.Version}" : url);

    [Fact]
    public void EveryView_LoadsTheFilesOfThePackageWithAVersion()
    {
        var views = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Merchello/App_Plugins/Merchello/Views"));
        var urls = Directory.EnumerateFiles(views, "*.cshtml", SearchOption.AllDirectories)
            .SelectMany(file => FileUrl().Matches(File.ReadAllText(file)).Select(m => (File: Path.GetFileName(file), Url: m.Value)))
            .ToList();

        urls.Count.ShouldBeGreaterThan(20);
        urls.Where(u => !u.Url.Contains("?v=@", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    [GeneratedRegex("""(?<=(?:src|href)=")~?/App_Plugins/Merchello/[^"]+\.(?:js|css)[^"]*""", RegexOptions.IgnoreCase)]
    private static partial Regex FileUrl();
}
