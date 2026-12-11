using Merchello.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors.ValueConverters;
using Xunit;

namespace Merchello.Tests.Services;

public class RichTextRendererTests
{
    [Theory]
    [InlineData(
        "<p>Before</p><umb-rte-block data-content-key=\"11111111-1111-1111-1111-111111111111\"></umb-rte-block><p>After</p>",
        "11111111-1111-1111-1111-111111111111")]
    [InlineData(
        "<umb-rte-block data-key=\"22222222-2222-2222-2222-222222222222\" data-content-key=\"11111111-1111-1111-1111-111111111111\"><!--Umbraco-Block--></umb-rte-block>",
        "11111111-1111-1111-1111-111111111111")]
    [InlineData(
        "<umb-rte-block class=\"custom-block\" data-key=\"22222222-2222-2222-2222-222222222222\" data-content-key=\"11111111-1111-1111-1111-111111111111\"></umb-rte-block>",
        "11111111-1111-1111-1111-111111111111")]
    [InlineData(
        "<umb-rte-block-inline data-content-key=\"11111111-1111-1111-1111-111111111111\" data-key=\"22222222-2222-2222-2222-222222222222\" class=\"inline-block\"><!--Umbraco-Block--></umb-rte-block-inline>",
        "11111111-1111-1111-1111-111111111111")]
    public void BlockRegex_MatchesUmbraco19AttributeOrderings(string markup, string expectedContentKey)
    {
        var match = RichTextRenderer.BlockRegex().Match(markup);

        match.Success.ShouldBeTrue();
        match.Groups["key"].Value.ShouldBe(expectedContentKey);
    }

    [Fact]
    public async Task RenderBlocksAsync_LibraryBlockMissingLocalContent_DegradesSilentlyWithoutThrowing()
    {
        var renderer = new RichTextRenderer(
            linkParser: null!,
            imageParser: null!,
            urlParser: null!,
            blockEditorConverter: null!,
            partialViewBlockEngine: null!,
            logger: NullLogger<RichTextRenderer>.Instance);

        var libraryBlockKey = Guid.NewGuid();
        var markup = $"<p>Intro</p><umb-rte-block data-key=\"{Guid.NewGuid()}\" data-content-key=\"{libraryBlockKey}\"></umb-rte-block><p>Outro</p>";
        var blocksData = new RichTextBlocksData
        {
            ContentData = []
        };

        var rendered = await renderer.RenderBlocksAsync(markup, blocksData);

        rendered.ShouldBe("<p>Intro</p><p>Outro</p>");
    }
}
