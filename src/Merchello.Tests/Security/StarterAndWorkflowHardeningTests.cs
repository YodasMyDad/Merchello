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

    [Fact]
    public void GitIgnore_ExcludesLocalStarterSiteDevelopmentAppSettings()
    {
        var gitIgnore = File.ReadAllText(Path.Combine(GetRepoRoot(), ".gitignore"));
        gitIgnore.ShouldContain("/src/Merchello.Site/appsettings.Development.json");
    }

    [Fact]
    public void ReleaseWorkflow_ValidatesTargetRefFromTrustedCheckoutBeforeSwitchingAndGatesPublishWithEnvironment()
    {
        var releaseYml = File.ReadAllText(Path.Combine(GetRepoRoot(), ".github", "workflows", "release.yml"));

        var validateScriptIndex = releaseYml.IndexOf("scripts/ci/validate-release-ref.sh", StringComparison.Ordinal);
        validateScriptIndex.ShouldBeGreaterThan(0);

        // Must never check out raw inputs.ref directly; checkout must occur only after validate-release-ref.sh succeeds.
        Regex.IsMatch(releaseYml, @"(?m)^\s*ref:\s*\$\{\{\s*inputs\.ref\s*\}\}").ShouldBeFalse();

        var checkoutValidatedIndex = releaseYml.IndexOf("ref: ${{ steps.validate_ref.outputs.checkout_ref }}", StringComparison.Ordinal);
        checkoutValidatedIndex.ShouldBeGreaterThan(validateScriptIndex);

        // Dispatch branch itself must be validated fail-closed.
        releaseYml.ShouldContain("DISPATCH_REF: ${{ github.ref }}");

        // Publish must be gated behind a protected deployment environment.
        releaseYml.ShouldContain("environment: nuget-release");

        // Nothing is packed or published unless every part of the tests passed. Without its own condition a job is
        // skipped when a job it needs failed, was cancelled or was skipped.
        var jobs = GetJobs(releaseYml);
        jobs["build-packages"].ShouldContain("\n    needs: [validate-and-test, dotnet-tests]\n");
        jobs["publish-nuget"].ShouldContain("\n    needs: [validate-and-test, dotnet-tests, build-packages]\n");
        // The parts come from the released commit: this file can be older or newer than its scripts.
        jobs["dotnet-tests"].ShouldContain("part: ${{ fromJSON(needs.validate-and-test.outputs.test_parts) }}");
        jobs["dotnet-tests"].ShouldContain("bash scripts/ci/run-tests.sh release ${{ matrix.part }} ");
        jobs["validate-and-test"].ShouldContain("bash scripts/ci/assert-test-parts.sh");
        jobs.Values.ShouldAllBe(job => !Regex.IsMatch(job, @"(?m)^\s+(- )?(if|continue-on-error):"));

        // Release validation must run marketplace parity, EF pending-model-changes, and JSON NuGet vulnerability checks.
        releaseYml.ShouldContain("scripts/ci/assert-marketplace-parity.sh");
        releaseYml.ShouldContain("scripts/ci/assert-symbol-packages.sh");
        releaseYml.ShouldContain("scripts/ci/assert-no-high-vulnerabilities.sh");
        releaseYml.ShouldContain("dotnet ef migrations has-pending-model-changes");
    }

    [Fact]
    public void GitHubWorkflows_JobsThatCanRequestAnOidcTokenAreBoundToAnEnvironmentAndBuildNothing()
    {
        var privilegedJobs = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(GetRepoRoot(), ".github", "workflows"), "*.yml"))
        {
            var content = File.ReadAllText(file).ReplaceLineEndings("\n");
            foreach (var job in Regex.Split(content[content.IndexOf("\njobs:\n", StringComparison.Ordinal)..], @"(?m)^  (?=[\w-]+:$)").Skip(1))
            {
                if (!job.Contains("id-token: write", StringComparison.Ordinal))
                {
                    continue;
                }

                var name = $"{Path.GetFileName(file)}/{job[..job.IndexOf(':')]}";
                privilegedJobs.Add(name);
                Regex.IsMatch(job, @"(?m)^    environment:").ShouldBeTrue($"{name} must wait for a deployment environment.");
                Regex.IsMatch(job, @"\b(npm|npx|node|python3?)\s|\bdotnet\s+(build|pack|restore|test|run|tool|new)\b|setup-node")
                    .ShouldBeFalse($"{name} can request an OIDC token, so it must not run package scripts or a build.");
            }
        }

        privilegedJobs.ShouldContain("release.yml/publish-nuget");
    }

    [Fact]
    public void CiWorkflow_TheCheckThatTheMainBranchWaitsForFailsUnlessTheChecksAndEveryPartPassed()
    {
        var jobs = GetJobs(File.ReadAllText(Path.Combine(GetRepoRoot(), ".github", "workflows", "ci.yml")));

        // The ruleset of main names these two checks. A check with another name would block every change for ever.
        jobs["client-tests"].ShouldContain("\n    name: Client Tests\n");
        var gate = jobs["dotnet-tests"];
        gate.ShouldContain("\n    name: .NET Tests\n");
        // GitHub takes a skipped job for a passed check, so the job always runs and looks at the results itself.
        gate.ShouldContain("\n    if: always()\n");
        gate.ShouldContain("\n    needs: [dotnet-checks, sqlite-tests]\n");
        gate.ShouldContain("CHECKS: ${{ needs.dotnet-checks.result }}\n");
        gate.ShouldContain("TESTS: ${{ needs.sqlite-tests.result }}\n");
        gate.ShouldContain("[[ \"${CHECKS}\" == \"success\" && \"${TESTS}\" == \"success\" ]]");
        jobs["dotnet-checks"].ShouldContain("bash scripts/ci/assert-test-parts.sh");
        jobs.Values.ShouldAllBe(job => !job.Contains("continue-on-error"));
    }

    private static Dictionary<string, string> GetJobs(string workflow)
    {
        var content = workflow.ReplaceLineEndings("\n");
        return Regex.Split(content[content.IndexOf("\njobs:\n", StringComparison.Ordinal)..], @"(?m)^  (?=[\w-]+:$)")
            .Skip(1)
            .ToDictionary(job => job[..job.IndexOf(':')]);
    }

    [Theory]
    [InlineData("ci.yml")]
    [InlineData("release.yml")]
    public void GitHubWorkflows_EveryJobHasATimeLimitAndNoJobNamesADotNetVersion(string file)
    {
        var content = File.ReadAllText(Path.Combine(GetRepoRoot(), ".github", "workflows", file)).ReplaceLineEndings("\n");
        var jobs = Regex.Split(content[content.IndexOf("\njobs:\n", StringComparison.Ordinal)..], @"(?m)^  (?=[\w-]+:$)").Skip(1).ToList();

        jobs.Count.ShouldBeGreaterThanOrEqualTo(3);
        jobs.Where(job => !Regex.IsMatch(job, @"(?m)^    timeout-minutes: \d+$")).ShouldBeEmpty();
        // The same file runs on v17/main, v18/main and v19/main, which need different SDKs (see global.json).
        content.ShouldNotMatch(@"(dotnet-version|dotnet-ef --version)[: ]+""?\d");
    }

    [Fact]
    public void CiWorkflowAndPackagingGuards_UseJsonVulnerabilityAuditAndCoverMerchelloSearchAndAllFrontendAssets()
    {
        var root = GetRepoRoot();
        var ciYml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        ciYml.ShouldContain("scripts/ci/assert-no-high-vulnerabilities.sh");
        ciYml.ShouldNotContain(@"^\s*>\s+\S+\s+\S+\s+(High|Critical)\b");
        ciYml.ShouldContain("scripts/ci/assert-marketplace-parity.sh");

        var symbolScript = File.ReadAllText(Path.Combine(root, "scripts", "ci", "assert-symbol-packages.sh"));
        var packableProjects = Directory.GetFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => File.ReadAllText(path).Contains("<GeneratePackageOnBuild>true</GeneratePackageOnBuild>", StringComparison.Ordinal))
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(name => !string.Equals(name, "Merchello.StarterSite.Template", StringComparison.Ordinal))
            .ToList();
        packableProjects.ShouldContain("Merchello.Search");
        foreach (var projectName in packableProjects)
        {
            symbolScript.ShouldContain($"\"{projectName}\"");
        }

        using var marketplaceJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "umbraco-marketplace-umbraco.community.merchello.json")));
        var relatedIds = marketplaceJson.RootElement.GetProperty("RelatedPackages")
            .EnumerateArray()
            .Select(p => p.GetProperty("PackageId").GetString())
            .ToList();
        relatedIds.ShouldContain("Umbraco.Community.Merchello.Search");

        var frontendAssetScript = File.ReadAllText(Path.Combine(root, "scripts", "ci", "assert-package-frontend-assets.sh"));
        frontendAssetScript.ShouldContain("staticwebassets/App_Plugins/Merchello/css/widgets.css");
        frontendAssetScript.ShouldContain("staticwebassets/App_Plugins/Merchello/js/checkout/post-purchase.js");
        frontendAssetScript.ShouldContain("staticwebassets/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js");
        frontendAssetScript.ShouldContain("staticwebassets/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js");
        frontendAssetScript.ShouldContain("staticwebassets/App_Plugins/Merchello/js/storefront/widgets.js");
    }
}
