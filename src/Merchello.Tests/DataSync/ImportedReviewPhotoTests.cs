using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Merchello.Core.DataSync;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Parameters;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Xunit;
using Constants = Umbraco.Cms.Core.Constants;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Reviews from another review service come with the photos of customers. Everybody can download them, so they must not say
/// where they were taken.
/// </summary>
public class ImportedReviewPhotoTests
{
    private const string Camera = "Phone of the reviewer";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HiddenData_IsOnlyKeptInPicturesOfTheShop(bool isPhotoOfACustomer)
    {
        var (stored, issues) = await ImportAsync(await CreatePhotoAsync(), isPhotoOfACustomer);

        issues.ShouldBeEmpty();
        var photo = stored.ShouldNotBeNull();
        Encoding.Latin1.GetString(photo).Contains(Camera, StringComparison.Ordinal).ShouldBe(!isPhotoOfACustomer);
        using var image = Image.Load(photo);
        (image.Width, image.Height).ShouldBe((6, 4));
    }

    [Fact]
    public async Task FileWithoutAPicture_IsNotImported()
    {
        var photo = await CreatePhotoAsync();

        var (stored, issues) = await ImportAsync([.. photo.Take(20), .. new byte[100]], isPhotoOfACustomer: true);

        stored.ShouldBeNull();
        issues.ShouldHaveSingleItem().Code.ShouldBe("image_import_failed");
    }

    private static async Task<byte[]> CreatePhotoAsync()
    {
        using var image = new Image<Rgba32>(6, 4);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Model, Camera);
        image.Metadata.ExifProfile = exif;
        using var stream = new MemoryStream();
        await image.SaveAsJpegAsync(stream);
        return stream.ToArray();
    }

    private static async Task<(byte[]? Stored, List<DataSyncIssue> Issues)> ImportAsync(byte[] photo, bool isPhotoOfACustomer)
    {
        var names = new DefaultShortStringHelper(new DefaultShortStringHelperConfig().WithDefault(new RequestHandlerSettings()));
        var type = new MediaType(names, -1) { Alias = Constants.Conventions.MediaTypes.Image };
        type.AddPropertyType(new PropertyType(names, Constants.PropertyEditors.Aliases.UploadField, ValueStorageType.Ntext, Constants.Conventions.Media.File));
        var total = 0L;
        var media = new Mock<IMediaService>();
        media.Setup(m => m.GetPagedChildren(5, It.IsAny<long>(), It.IsAny<int>(), out total, null, null)).Returns([]);
        media.Setup(m => m.CreateMedia(It.IsAny<string>(), 5, It.IsAny<string>(), It.IsAny<int>()))
            .Returns((string name, int parentId, string _, int _) => new Media(name, parentId, type));

        byte[]? stored = null;
        var files = new Mock<IFileSystem>();
        files.Setup(f => f.AddFile(It.IsAny<string>(), It.IsAny<Stream>())).Callback((string _, Stream content) => stored = Read(content));
        files.Setup(f => f.AddFile(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<bool>())).Callback((string _, Stream content, bool _) => stored = Read(content));
        files.Setup(f => f.GetUrl(It.IsAny<string>())).Returns("/media/photo.jpg");
        var paths = new Mock<IMediaPathScheme>();
        paths.Setup(p => p.GetFilePath(It.IsAny<MediaFileManager>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>())).Returns("photo.jpg");
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new PhotoHandler(photo)));

        var service = new DataSyncMediaService(
            media.Object,
            new MediaFileManager(files.Object, paths.Object, NullLogger<MediaFileManager>.Instance, names, Mock.Of<IServiceProvider>(), null!),
            new MediaUrlGeneratorCollection(() => []),
            names,
            Mock.Of<IContentTypeBaseServiceProvider>(),
            clients.Object,
            new DataSyncIssueFactory(),
            Options.Create(new DataSyncSettings()));
        List<DataSyncIssue> issues = [];
        await service.ImportImageAsync(new DataSyncImportImageParameters
        {
            RunId = Guid.NewGuid(),
            Handle = "scarf",
            Field = "PictureUrls",
            ImageUrl = "https://img.example.com/photo.jpg",
            ParentMediaId = 5,
            RemoveHiddenData = isPhotoOfACustomer,
            Issues = issues,
            SessionCache = []
        });
        return (stored, issues);
    }

    private static byte[] Read(Stream content)
    {
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        return copy.ToArray();
    }

    private sealed class PhotoHandler(byte[] photo) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(photo);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
