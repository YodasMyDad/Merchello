using System.Text.RegularExpressions;
using Merchello.Site.Shared.Services;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.StarterSite;

/// <summary>
/// The bundled product photos belong to the sample products. The pages of the starter site must never show one for a
/// product without a picture, because it is a photo of something else.
/// </summary>
public class StarterProductPhotoUseTests
{
    [Fact]
    public void OnlyThePhotoJob_UsesTheBundledProductPhotos()
    {
        var site = Path.Combine(RepositoryRoot.Path, "src", "Merchello.Site");
        string[] allowed = ["StarterProductImageCatalog.cs", "StarterProductMediaSyncService.cs"];
        var files = new[] { "Basket", "Category", "Home", "Shared", "Views", Path.Combine("wwwroot", "scripts") }
            .SelectMany(folder => Directory.GetFiles(Path.Combine(site, folder), "*.*", SearchOption.AllDirectories))
            .Where(file => Path.GetExtension(file) is ".cs" or ".cshtml" or ".js")
            .ToList();
        files.Count.ShouldBeGreaterThan(20);

        files
            .Where(file => !allowed.Contains(Path.GetFileName(file)))
            .Where(file => Regex.IsMatch(File.ReadAllText(file), "Get(Product|Variant)ImagePath|images/starter/products"))
            .Select(file => Path.GetRelativePath(site, file))
            .ShouldBeEmpty();
    }

    [Theory]
    [InlineData("clothing", "Clothing", "/images/starter/cat-clothing.jpg")]
    [InlineData("drinkware", "Drinkware", "/images/starter/cat-drinkware.jpg")]
    [InlineData("garden-tools", "Garden Tools", null)]
    [InlineData(null, null, null)]
    public void CategoryPhoto_IsOnlyForTheCategoriesOfTheStarterSite(string? segment, string? name, string? expected) =>
        StarterProductImageCatalog.GetCategoryImagePath(segment, name).ShouldBe(expected);
}
