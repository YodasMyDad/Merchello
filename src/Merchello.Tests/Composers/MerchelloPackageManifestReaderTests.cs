using System.Text.Json;
using Merchello.Composers;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Composers;

public class MerchelloPackageManifestReaderTests
{
    [Fact]
    public async Task ReadPackageManifestsAsync_ReturnsDynamicNonZeroVersionAndBundleExtension()
    {
        var reader = new MerchelloPackageManifestReader();

        var manifests = (await reader.ReadPackageManifestsAsync()).ToList();

        manifests.Count.ShouldBe(1);
        var manifest = manifests[0];
        manifest.Id.ShouldBe("Merchello");
        manifest.Name.ShouldBe("Merchello");
        manifest.AllowPublicAccess.ShouldBeFalse();
        manifest.AllowTelemetry.ShouldBeTrue();
        manifest.Version.ShouldNotBeNullOrWhiteSpace();
        manifest.Version.ShouldNotBe("0.0.0");
        manifest.Version.ShouldNotContain("+");

        manifest.Extensions.ShouldNotBeNull();
        manifest.Extensions.Length.ShouldBe(1);

        var extensionJson = JsonSerializer.Serialize(manifest.Extensions[0]);
        using var doc = JsonDocument.Parse(extensionJson);
        doc.RootElement.GetProperty("type").GetString().ShouldBe("bundle");
        doc.RootElement.GetProperty("alias").GetString().ShouldBe("Merchello.Bundle");
        doc.RootElement.GetProperty("js").GetString().ShouldBe("/App_Plugins/Merchello/merchello.js");
    }
}
