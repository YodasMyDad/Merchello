using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Xunit;

namespace Merchello.Tests.DigitalProducts;

/// <summary>
/// A paid file is delivered from wherever the site keeps its media, and only a delivered file counts as a download.
/// </summary>
public sealed class DownloadStorageTests : IDisposable
{
    private const string MediaPath = "/media/abc/book.pdf";

    private readonly Mock<IFileSystem> _storage = new();
    private readonly Mock<IDigitalProductService> _downloads = new();
    private readonly string _webRoot = Directory.CreateTempSubdirectory("merchello-downloads-").FullName;

    public DownloadStorageTests()
    {
        _downloads
            .Setup(d => d.RecordDownloadAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<bool> { ResultObject = true });
    }

    public void Dispose() => Directory.Delete(_webRoot, recursive: true);

    [Theory]
    [InlineData(MediaPath)]
    [InlineData("{\"src\":\"/media/abc/book.pdf\",\"crops\":[]}")]
    public async Task MediaInCloudStorage_IsDelivered(string umbracoFile)
    {
        StoreInCloud(MediaPath, "cloud book");

        var result = await DownloadAsync(umbracoFile);

        var file = result.ShouldBeOfType<FileStreamResult>();
        file.ContentType.ShouldBe("application/pdf");
        file.FileDownloadName.ShouldBe("My book.pdf");
        (await ReadAsync(file)).ShouldBe("cloud book");
        VerifyRecorded(Times.Once());
    }

    [Fact]
    public async Task MediaInCloudStorage_OldCopyIsStillOnDisk_DeliversTheOneInTheCloud()
    {
        WriteToWebRoot("media/abc/book.pdf", "old copy");
        StoreInCloud(MediaPath, "cloud book");

        (await ReadAsync((await DownloadAsync(MediaPath)).ShouldBeOfType<FileStreamResult>())).ShouldBe("cloud book");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileOnlyUnderTheWebRoot_IsDelivered(bool hasMediaStorage)
    {
        WriteToWebRoot("media/abc/book.pdf", "local book");

        var result = await DownloadAsync(MediaPath, hasMediaStorage);

        (await ReadAsync(result.ShouldBeOfType<FileStreamResult>())).ShouldBe("local book");
    }

    [Fact]
    public async Task FileIsNowhere_NotFoundAndNoDownloadUsed()
    {
        (await DownloadAsync(MediaPath)).ShouldBeOfType<NotFoundObjectResult>();

        VerifyRecorded(Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StorageFails_TellsTheShopperAndUsesNoDownload(bool alreadyOnLookup)
    {
        if (alreadyOnLookup)
        {
            _storage.Setup(s => s.FileExists(MediaPath)).Throws(new IOException("storage is down"));
        }
        else
        {
            _storage.Setup(s => s.FileExists(MediaPath)).Returns(true);
            _storage.Setup(s => s.OpenFile(MediaPath)).Throws(new IOException("storage is down"));
        }

        var result = await DownloadAsync(MediaPath);

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(503);
        VerifyRecorded(Times.Never());
    }

    [Fact]
    public async Task LimitIsReachedMeanwhile_FileIsClosed()
    {
        var content = StoreInCloud(MediaPath, "cloud book");
        var refused = new CrudResult<bool>();
        refused.Messages.Add(new ResultMessage { Message = "Download limit reached", ResultMessageType = ResultMessageType.Error });
        _downloads.Setup(d => d.RecordDownloadAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(refused);

        var result = await DownloadAsync(MediaPath);

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(403);
        content.CanRead.ShouldBeFalse();
    }

    [Theory]
    [InlineData("/media/../appsettings.json")]
    [InlineData("/media/abc/../../../appsettings.json")]
    [InlineData("..\\appsettings.json")]
    public async Task PathLeavesTheMediaFolder_IsRefusedWithoutAskingTheStorage(string path)
    {
        WriteToWebRoot("appsettings.json", "secret");

        (await DownloadAsync(path)).ShouldBeOfType<ForbidResult>();

        _storage.VerifyNoOtherCalls();
        VerifyRecorded(Times.Never());
    }

    [Fact]
    public async Task StorageSaysThePathIsNotAllowed_IsRefused()
    {
        _storage.Setup(s => s.FileExists(MediaPath)).Throws(new UnauthorizedAccessException());

        (await DownloadAsync(MediaPath)).ShouldBeOfType<ForbidResult>();
    }

    private MemoryStream StoreInCloud(string path, string content)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        _storage.Setup(s => s.FileExists(path)).Returns(true);
        _storage.Setup(s => s.OpenFile(path)).Returns(stream);
        return stream;
    }

    private void WriteToWebRoot(string relativePath, string content)
    {
        var path = Path.Combine(_webRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
    }

    private void VerifyRecorded(Times times) =>
        _downloads.Verify(d => d.RecordDownloadAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), times);

    private static async Task<string> ReadAsync(FileStreamResult result)
    {
        using var reader = new StreamReader(result.FileStream);
        return await reader.ReadToEndAsync();
    }

    private async Task<IActionResult> DownloadAsync(string umbracoFile, bool hasMediaStorage = true)
    {
        var link = new DownloadLink { Id = Guid.NewGuid(), MediaId = Guid.NewGuid().ToString(), FileName = "My book" };
        _downloads
            .Setup(d => d.ValidateDownloadTokenAsync(It.IsAny<ValidateDownloadTokenParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<DownloadLink> { ResultObject = link });

        var media = new Mock<IMedia>();
        media.Setup(m => m.GetValue<string>("umbracoFile", null, null, false)).Returns(umbracoFile);
        var mediaService = new Mock<IMediaService>();
        mediaService.Setup(m => m.GetById(Guid.Parse(link.MediaId))).Returns(media.Object);

        var member = new Mock<MemberIdentityUser>();
        member.Object.Key = Guid.NewGuid();
        var members = new Mock<IMemberManager>();
        members.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(member.Object);
        var customers = new Mock<ICustomerService>();
        customers
            .Setup(c => c.GetByMemberKeyAsync(member.Object.Key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = Guid.NewGuid(), Email = "reader@example.com" });

        var controller = new DownloadsController(
            _downloads.Object,
            mediaService.Object,
            customers.Object,
            Mock.Of<IInvoiceService>(),
            members.Object,
            Mock.Of<IWebHostEnvironment>(e => e.WebRootPath == _webRoot),
            mediaFileManager: hasMediaStorage
                ? new MediaFileManager(
                    _storage.Object,
                    Mock.Of<IMediaPathScheme>(),
                    NullLogger<MediaFileManager>.Instance,
                    Mock.Of<IShortStringHelper>(),
                    Mock.Of<IServiceProvider>(),
                    new Lazy<ICoreScopeProvider>(() => Mock.Of<ICoreScopeProvider>()))
                : null);

        return await controller.Download("token", CancellationToken.None);
    }
}
