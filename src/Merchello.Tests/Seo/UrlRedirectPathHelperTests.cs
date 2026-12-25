using Merchello.Core.Seo.Helpers;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Seo;

public class UrlRedirectPathHelperTests
{
    [Theory]
    [InlineData("old-product", "/old-product")]
    [InlineData("/Old-Product/", "/old-product")]
    [InlineData("  /products//winter-coat/  ", "/products/winter-coat")]
    [InlineData("/produkter/Blå-Jakke/", "/produkter/blå-jakke")]
    public void TryNormalizeSourcePath_ValidPaths_NormalizesConsistently(string raw, string expected)
    {
        UrlRedirectPathHelper.TryNormalizeSourcePath(raw, out var normalized, out var error).ShouldBeTrue(error);
        normalized.ShouldBe(expected);
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData("https://evil.example/phish")]
    [InlineData("http://evil.example/phish")]
    [InlineData("//evil.example/phish")]
    [InlineData("/\\evil.example/phish")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/products/../admin")]
    [InlineData("/products/shoe?utm_source=ads")]
    [InlineData("/products/bad\r\nheader")]
    [InlineData("/umbraco/backoffice")]
    [InlineData("/api/merchello/test")]
    [InlineData("/App_Plugins/Merchello/test.js")]
    [InlineData("/sitemap-products.xml")]
    [InlineData("/merchello/mcp")]
    [InlineData("/merchello/something")]
    [InlineData("/checkout")]
    [InlineData("/checkout/payment")]
    [InlineData("/api/v1/orders")]
    [InlineData("/discount/SAVE10")]
    [InlineData("/foo%3abar")]
    [InlineData("/.well-known/ucp")]
    public void TryNormalizeSourcePath_UnsafeOrReservedPaths_Rejects(string raw)
    {
        UrlRedirectPathHelper.TryNormalizeSourcePath(raw, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    /// <summary>
    /// Guard: this was right already. The order attribution middleware had the mistake that this would catch.
    /// </summary>
    [Theory]
    [InlineData("/umbraco-hoodie")]
    [InlineData("/merchello-mug")]
    [InlineData("/checkout-counter")]
    [InlineData("/discount-shoes")]
    [InlineData("/sitemap-products-poster")]
    public void TryNormalizeSourcePath_PathThatOnlyStartsLikeAReservedOne_Accepts(string raw)
    {
        UrlRedirectPathHelper.TryNormalizeSourcePath(raw, out var path, out _).ShouldBeTrue();
        path.ShouldBe(raw);
    }

    [Fact]
    public void TryNormalizeSourcePath_OverMaxLength_Rejects()
    {
        var oversized = "/" + new string('a', UrlRedirectPathHelper.MaxPathLength + 5);
        UrlRedirectPathHelper.TryNormalizeSourcePath(oversized, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("new-product", "/new-product")]
    [InlineData("/Products/New-Coat/", "/products/new-coat")]
    [InlineData("/checkout", "/checkout")]
    public void TryNormalizeTargetPath_ValidRelativePathsIncludingRoot_Succeeds(string raw, string expected)
    {
        UrlRedirectPathHelper.TryNormalizeTargetPath(raw, out var normalized, out var error).ShouldBeTrue(error);
        normalized.ShouldBe(expected);
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData("https://evil.example/steal")]
    [InlineData("//evil.example/steal")]
    [InlineData("/\\evil.example")]
    [InlineData("data:text/html,<h1>x</h1>")]
    [InlineData("/products/../secret")]
    [InlineData("/new\nLocation: https://evil.example")]
    public void TryNormalizeTargetPath_OpenRedirectOrInjection_Rejects(string raw)
    {
        UrlRedirectPathHelper.TryNormalizeTargetPath(raw, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("/produkter/blå-jakke", "/produkter/bl%C3%A5-jakke")]
    [InlineData("/products/café latte", "/products/caf%C3%A9%20latte")]
    [InlineData("/", "/")]
    public void EscapePathSegments_NonAsciiPaths_ProducesRfc3986EscapedSegments(string input, string expected)
    {
        UrlRedirectPathHelper.EscapePathPreservingSlashes(input).ShouldBe(expected);
    }

    [Theory]
    [InlineData("/products/shoe?utm_source=ads#top", "/products/shoe")]
    [InlineData("/Products/Winter-Coat/", "/products/winter-coat")]
    public void NormalizeLookupPath_StripsQueryFragmentAndNormalizesLowercase(string input, string expected)
    {
        UrlRedirectPathHelper.NormalizeLookupPath(input).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, null, "")]
    [InlineData("   ", null, "")]
    [InlineData("DA-dk", "da-DK", "da-dk")]
    public void CultureHelpers_NormalizeLowercaseAndEmptyKey(string? input, string? expectedCulture, string expectedKey)
    {
        var (culture, cultureKey) = UrlRedirectPathHelper.NormalizeCulture(input);
        culture.ShouldBe(expectedCulture);
        cultureKey.ShouldBe(expectedKey);
    }
}
