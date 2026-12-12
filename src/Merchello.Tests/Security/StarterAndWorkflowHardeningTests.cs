using System.Text.Json;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Security;

public class StarterAndWorkflowHardeningTests
{
    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Merchello.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing src/Merchello.sln.");
    }

    [Fact]
    public void StarterSiteBaseAppSettings_HasNoUnattendedCredentialsAndDisablesInstallSeedData()
    {
        var path = Path.Combine(GetRepoRoot(), "src", "Merchello.Site", "appsettings.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));

        var cms = doc.RootElement.GetProperty("Umbraco").GetProperty("CMS");
        cms.TryGetProperty("Unattended", out _).ShouldBeFalse();

        var merchello = doc.RootElement.GetProperty("Merchello");
        merchello.GetProperty("InstallSeedData").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public void GitHubWorkflows_UseShaPinnedActionsMinimalPermissionsAndNoShellInputInterpolation()
    {
        var workflowsDir = Path.Combine(GetRepoRoot(), ".github", "workflows");
        var workflowFiles = Directory.GetFiles(workflowsDir, "*.yml");
        workflowFiles.Length.ShouldBeGreaterThanOrEqualTo(3);

        var usesRegex = new Regex(@"uses:\s*([^\s#]+)", RegexOptions.Compiled);
        var shaPinnedRegex = new Regex(@"^[^@]+@[0-9a-f]{40}$", RegexOptions.Compiled);

        foreach (var file in workflowFiles)
        {
            var content = File.ReadAllText(file);
            var fileName = Path.GetFileName(file);

            // Top-level permissions must be declared explicitly
            Regex.IsMatch(content, @"(?m)^permissions:\s*\r?\n\s+contents:\s*read\b")
                .ShouldBeTrue($"{fileName} must declare explicit top-level 'permissions: contents: read'.");

            // Every third-party action must be pinned to a full 40-char commit SHA
            foreach (Match match in usesRegex.Matches(content))
            {
                var actionRef = match.Groups[1].Value;
                shaPinnedRegex.IsMatch(actionRef)
                    .ShouldBeTrue($"{fileName} uses unpinned action '{actionRef}'.");
            }

            // No direct ${{ inputs.* }} or ${{ needs.*.outputs.* }} interpolation inside bash run blocks
            var lines = content.Split('\n');
            var inRunBlock = false;
            var runIndent = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                var rawLine = lines[i].TrimEnd('\r');
                var trimmed = rawLine.TrimStart();
                var indent = rawLine.Length - trimmed.Length;

                if (inRunBlock && !string.IsNullOrWhiteSpace(trimmed) && indent <= runIndent)
                {
                    inRunBlock = false;
                }

                if (trimmed.StartsWith("run:", StringComparison.Ordinal))
                {
                    if (trimmed.Contains("${{ inputs.", StringComparison.Ordinal) ||
                        trimmed.Contains("${{ needs.", StringComparison.Ordinal))
                    {
                        Assert.Fail($"{fileName}:{i + 1} interpolates expression directly in run: '{trimmed}'.");
                    }

                    if (trimmed.EndsWith("|", StringComparison.Ordinal) || trimmed.EndsWith(">", StringComparison.Ordinal))
                    {
                        inRunBlock = true;
                        runIndent = indent;
                    }

                    continue;
                }

                if (inRunBlock)
                {
                    (rawLine.Contains("${{ inputs.", StringComparison.Ordinal) ||
                     rawLine.Contains("${{ needs.", StringComparison.Ordinal))
                        .ShouldBeFalse($"{fileName}:{i + 1} interpolates workflow expression inside run block.");
                }
            }
        }

        // docs.yml must not grant pages: write or id-token: write at workflow top-level
        var docsContent = File.ReadAllText(Path.Combine(workflowsDir, "docs.yml"));
        var jobsIndex = docsContent.IndexOf("jobs:", StringComparison.Ordinal);
        jobsIndex.ShouldBeGreaterThan(0);
        var docsHeader = docsContent[..jobsIndex];
        docsHeader.ShouldNotContain("pages: write");
        docsHeader.ShouldNotContain("id-token: write");
    }

    [Fact]
    public void ClientWatchScriptAndStarterTemplateScript_PreserveCheckoutAssetsAndExcludeWildcardSchemas()
    {
        var root = GetRepoRoot();
        using var pkg = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src", "Merchello", "Client", "package.json")));
        var watch = pkg.RootElement.GetProperty("scripts").GetProperty("watch").GetString();
        watch.ShouldNotBeNull();
        watch.ShouldContain("build:checkout");
        watch.ShouldContain("build:widgets");
        watch.ShouldContain("--no-emptyOutDir");

        var script = File.ReadAllText(Path.Combine(root, "scripts", "prepare-starter-template.ps1"));
        script.ShouldContain("appsettings-schema.*.json");
    }

    [Fact]
    public void StarterSiteViews_EliminateAlpineOptionAliasInterpolationAndUnvalidatedCssHexInterpolation()
    {
        var root = GetRepoRoot();

        var optionSelectorPath = Path.Combine(
            root, "src", "Merchello.Site", "Views", "Shared", "Components", "ProductOptionSelector", "Default.cshtml");
        var optionSelector = File.ReadAllText(optionSelectorPath);
        optionSelector.ShouldNotContain("'@Model.OptionAlias'");
        optionSelector.ShouldContain("data-option-alias=\"@Model.OptionAlias\"");
        optionSelector.ShouldContain("$el.dataset.optionAlias");
        optionSelector.ShouldNotContain("style=\"background-color: @(value.HexValue");

        var addonSelectorPath = Path.Combine(
            root, "src", "Merchello.Site", "Views", "Shared", "Components", "ProductAddonSelector", "Default.cshtml");
        var addonSelector = File.ReadAllText(addonSelectorPath);
        addonSelector.ShouldNotContain("style=\"background-color: @(value.HexValue");
        addonSelector.ShouldContain("StorefrontSiteHelper.SanitizeCssHexColor(value.HexValue)");

        var filtersPath = Path.Combine(
            root, "src", "Merchello.Site", "Views", "Shared", "Components", "ProductFilters", "Default.cshtml");
        var filters = File.ReadAllText(filtersPath);
        filters.ShouldNotContain("style=\"background-color: @filter.HexColour;");
        filters.ShouldContain("StorefrontSiteHelper.SanitizeCssHexColor(filter.HexColour)");

        var categoryPath = Path.Combine(root, "src", "Merchello.Site", "Views", "Category.cshtml");
        var category = File.ReadAllText(categoryPath);
        category.ShouldNotContain("style=\"background-color: @activeFilter.HexColour;");
        category.ShouldContain("StorefrontSiteHelper.SanitizeCssHexColor(activeFilter.HexColour)");
    }

    [Fact]
    public void StarterSiteLayout_PinsAllJsDelivrAssetsWithExactSemverAndSri()
    {
        var root = GetRepoRoot();
        var layoutPath = Path.Combine(root, "src", "Merchello.Site", "Views", "Website.cshtml");
        var layout = File.ReadAllText(layoutPath);

        var tagRegex = new Regex(@"<(?:script|link)\b[^>]*cdn\.jsdelivr\.net[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var exactVersionRegex = new Regex(@"cdn\.jsdelivr\.net/npm/[^/@""'\s]+@\d+\.\d+\.\d+/", RegexOptions.IgnoreCase);
        var integrityRegex = new Regex(@"\bintegrity\s*=\s*""sha384-[A-Za-z0-9+/=]{64}""", RegexOptions.IgnoreCase);
        var crossoriginRegex = new Regex(@"\bcrossorigin\s*=\s*""anonymous""", RegexOptions.IgnoreCase);

        var matches = tagRegex.Matches(layout);
        matches.Count.ShouldBeGreaterThanOrEqualTo(5);

        foreach (Match match in matches)
        {
            var tag = match.Value;
            exactVersionRegex.IsMatch(tag).ShouldBeTrue($"Unpinned jsDelivr asset tag: {tag}");
            integrityRegex.IsMatch(tag).ShouldBeTrue($"Missing SHA-384 SRI integrity on tag: {tag}");
            crossoriginRegex.IsMatch(tag).ShouldBeTrue($"Missing crossorigin=\"anonymous\" on tag: {tag}");
        }
    }

    [Fact]
    public void StarterSiteYouTubeHelper_UsesStrictHostAndVideoIdValidationWithoutRawEcho()
    {
        var root = GetRepoRoot();
        var helperPath = Path.Combine(root, "src", "Merchello.Site", "Shared", "Extensions", "HtmlHelperExtensions.cs");
        var source = File.ReadAllText(helperPath);

        source.ShouldNotContain("IndexOf(\"youtube.com\"");
        source.ShouldNotContain("return url;");
        source.ShouldContain("AllowedYouTubeHosts");
        source.ShouldContain("^[A-Za-z0-9_-]{11}$");
        source.ShouldContain("HtmlEncoder.Default.Encode");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("javascript:alert(1)")]
    [InlineData("javascript://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("https://youtube.com.evil.test/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://evilyoutube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com.evil.test/embed/dQw4w9WgXcQ")]
    [InlineData("https://evil.test/?u=https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQx")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ12")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgX")]
    [InlineData("https://www.youtube.com/watch?v=\"><script>alert(1)</script>")]
    [InlineData("https://www.youtube.com/embed/dQw4w9WgXc%22")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgX%3Cs")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ\"onload=\"alert(1)")]
    public void StarterSiteYouTubeHelper_RejectsUnsafeOrMalformedInput_WithEmptyOutput(string? url)
    {
        var embed = Merchello.Site.Shared.Extensions.HtmlHelperExtensions.EmbedYouTubeVideo(
            Moq.Mock.Of<Microsoft.AspNetCore.Mvc.Rendering.IHtmlHelper>(),
            url);

        embed.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtube.com/watch?v=dQw4w9WgXcQ&t=42s")]
    [InlineData("https://m.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/embed/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ")]
    [InlineData("www.youtube-nocookie.com/embed/dQw4w9WgXcQ")]
    public void StarterSiteYouTubeHelper_ValidUrl_ProducesEmbedForTheElevenCharacterId(string url)
    {
        var embed = Merchello.Site.Shared.Extensions.HtmlHelperExtensions.EmbedYouTubeVideo(
            Moq.Mock.Of<Microsoft.AspNetCore.Mvc.Rendering.IHtmlHelper>(),
            url);

        embed.ShouldStartWith("<iframe src=\"https://www.youtube.com/embed/dQw4w9WgXcQ?rel=0\"");
        embed.ShouldEndWith("</iframe>");
        Regex.Matches(embed, "<").Count.ShouldBe(2, "The id must be the only caller-controlled text and it must not open markup.");
    }

    [Fact]
    public void StarterSiteYouTubeHelper_IdWithHyphenAndUnderscore_IsEmbeddedVerbatimAndAttributeSafe()
    {
        var embed = Merchello.Site.Shared.Extensions.HtmlHelperExtensions.EmbedYouTubeVideo(
            Moq.Mock.Of<Microsoft.AspNetCore.Mvc.Rendering.IHtmlHelper>(),
            "https://youtu.be/a-B_c1D2e3F");

        embed.ShouldContain("src=\"https://www.youtube.com/embed/a-B_c1D2e3F?rel=0\"");
    }
}
