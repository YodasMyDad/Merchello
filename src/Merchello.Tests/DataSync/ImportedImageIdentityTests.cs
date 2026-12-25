using System.Net;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.DataSync;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Parameters;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Two pictures are the same when their address is the same, apart from what changes with every export.
/// </summary>
public class ImportedImageIdentityTests
{
    [Theory]
    [InlineData("https://img.example.com/image.php?id=1", "https://img.example.com/image.php?id=2")]
    [InlineData("https://img.example.com/get?id=1", "https://img.example.com/get?id=2")]
    [InlineData("https://img.example.com/a.jpg?v=1", "https://img.example.com/a.jpg?v=2")]
    [InlineData("https://one.example.com/a.jpg", "https://two.example.com/a.jpg")]
    [InlineData("https://img.example.com/Ab.jpg", "https://img.example.com/aB.jpg")]
    [InlineData("https://img.example.com/get?sr=1", "https://img.example.com/get?sr=2")]
    public void DifferentPictures_GetDifferentNames(string first, string second)
    {
        DataSyncMediaService.BuildDeterministicMediaName(new Uri(first))
            .ShouldNotBe(DataSyncMediaService.BuildDeterministicMediaName(new Uri(second)));
        DataSyncMediaService.IsImportedFrom(StoredAs(first), second).ShouldBeFalse();
        DataSyncMediaService.IsImportedFrom(StoredAs(first), first).ShouldBeTrue();
    }

    /// <summary>
    /// Guards the other side of the identity: since it includes the query string, a part that changes with every export must
    /// be left out. Earlier releases left the whole query string out.
    /// </summary>
    [Theory]
    [InlineData("https://b.s3.amazonaws.com/get?id=1&X-Amz-Date=1&X-Amz-Signature=aa", "https://b.s3.amazonaws.com/get?id=1&X-Amz-Date=2&X-Amz-Signature=bb")]
    [InlineData("https://a.blob.core.windows.net/c/a.png?sv=1&se=2026&sr=b&sig=aa", "https://a.blob.core.windows.net/c/a.png?sv=1&se=2027&sr=b&sig=bb")]
    [InlineData("https://d1.cloudfront.net/a.png?Expires=1&Signature=a&Key-Pair-Id=k", "https://d1.cloudfront.net/a.png?Expires=2&Signature=b&Key-Pair-Id=k")]
    [InlineData("https://img.example.com/a.png", "https://IMG.example.com/a.png?utm_source=feed")]
    [InlineData("http://img.example.com/a.png", "https://img.example.com/a.png#top")]
    public void SamePicture_WithANewSignature_KeepsItsName(string first, string second)
    {
        DataSyncMediaService.IsImportedFrom(StoredAs(first), second).ShouldBeTrue();
    }

    [Theory]
    [InlineData("https://cdn.shopify.com/s/files/1/Gi.jpg?v=17", true)]
    [InlineData("https://img.example.com/pictures/12", true)]
    [InlineData("https://img.example.com/image.php?id=1", false)] // The earlier name was the same for every id
    public async Task PictureFromAnEarlierRelease_IsFoundAgain_WhenItsNameWasItsOwn(string url, bool isFound)
    {
        var earlier = CreateMedia(EarlierNameOf(url));

        var (key, requests) = await ImportAsync(url, earlier);

        DataSyncMediaService.IsImportedFrom($"/media/1/{earlier.Name}.jpg", url).ShouldBe(isFound);
        key.ShouldBe(isFound ? earlier.Key : null);
        requests.ShouldBe(isFound ? 0 : 1);
    }

    [Fact]
    public async Task AnotherPictureOfTheSameScript_IsDownloaded()
    {
        const string first = "https://img.example.com/image.php?id=1";
        var stored = CreateMedia(DataSyncMediaService.BuildDeterministicMediaName(new Uri(first)));

        (await ImportAsync(first, stored)).ShouldBe((stored.Key, 0));
        (await ImportAsync("https://img.example.com/image.php?id=2", stored)).ShouldBe((null, 1));
    }

    [Fact]
    public async Task PictureWithTheNewName_IsPreferredToTheEarlierOne()
    {
        const string url = "https://cdn.shopify.com/s/files/1/Gi.jpg?v=18";
        var current = CreateMedia(DataSyncMediaService.BuildDeterministicMediaName(new Uri(url)));

        (await ImportAsync(url, CreateMedia(EarlierNameOf(url)), current)).Key.ShouldBe(current.Key);
    }

    private static string StoredAs(string url) =>
        $"/media/abc/{DataSyncMediaService.BuildDeterministicMediaName(new Uri(url))}.jpg";

    private static string EarlierNameOf(string url)
    {
        var path = new Uri(url).AbsolutePath;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..8].ToLowerInvariant();
        return $"{Path.GetFileNameWithoutExtension(path)}-{hash}";
    }

    private static IMedia CreateMedia(string name)
    {
        var contentType = new Mock<ISimpleContentType>();
        contentType.SetupGet(t => t.Alias).Returns("Image");
        var media = new Mock<IMedia>();
        media.SetupGet(m => m.Key).Returns(Guid.NewGuid());
        media.SetupGet(m => m.Name).Returns(name);
        media.SetupGet(m => m.ContentType).Returns(contentType.Object);
        return media.Object;
    }

    /// <summary>
    /// The shop of the pictures answers 404, so a picture that is not in the folder gives no key and one request.
    /// </summary>
    private static async Task<(Guid? Key, int Requests)> ImportAsync(string url, params IMedia[] folder)
    {
        var total = (long)folder.Length;
        var mediaService = new Mock<IMediaService>();
        mediaService
            .Setup(m => m.GetPagedChildren(5, It.IsAny<long>(), It.IsAny<int>(), out total, null, null))
            .Returns(folder);
        var handler = new NotFoundHandler();
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var service = new DataSyncMediaService(
            mediaService.Object,
            null!,
            null!,
            null!,
            null!,
            clients.Object,
            new DataSyncIssueFactory(),
            Options.Create(new DataSyncSettings()));

        var key = await service.ImportImageAsync(new DataSyncImportImageParameters
        {
            RunId = Guid.NewGuid(),
            Handle = "gi",
            Field = "Image",
            ImageUrl = url,
            ParentMediaId = 5,
            ContinueOnFailure = true,
            Issues = [],
            SessionCache = []
        });
        return (key, handler.Requests);
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
