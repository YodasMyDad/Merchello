using System.Net;
using System.Text;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.ProductSync;
using Merchello.Core.ProductSync.Dtos;
using Merchello.Core.ProductSync.Factories;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.ProductSync.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ProductSync;

/// <summary>
/// Runs the exports and imports of the product sync on the real product services. Files stay in memory and every picture
/// download fails, so <see cref="Downloads"/> shows what an import tried to fetch.
/// </summary>
internal sealed class ProductSyncTestRunner(ServiceTestFixture fixture, IEFCoreScopeProvider<MerchelloDbContext>? scopeProvider = null)
{
    // An address instead of a name, because the import looks the host of every picture up
    public const string WebsiteUrl = "https://93.184.216.34";

    private readonly Dictionary<string, MemoryStream> _files = [];

    public List<string> Downloads { get; } = [];

    /// <summary>
    /// Runs during the download of a picture, so in the middle of the import of a product.
    /// </summary>
    public Func<CancellationToken, Task>? OnDownload { get; init; }

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The files that exist now.
    /// </summary>
    public IReadOnlyCollection<string> Files => _files.Keys;

    /// <summary>
    /// Runs before an export file is made.
    /// </summary>
    public Func<Task>? OnExport { get; init; }

    /// <summary>
    /// The paths of pictures in the media library that do not follow from their key.
    /// </summary>
    public Dictionary<Guid, string> MediaPaths { get; } = [];

    public async Task<string> ExportAsync(ProductSyncProfile profile)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var service = CreateService();
        var start = await service.StartExportAsync(new StartProductExportDto { Profile = profile }, "user", "User");
        start.Success.ShouldBeTrue(string.Join("; ", start.Messages.Select(m => m.Message)));
        (await service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        var artifact = await service.OpenExportArtifactAsync(start.ResultObject!.Id);
        artifact.ShouldNotBeNull();
        using var reader = new StreamReader(artifact.Value.Stream);
        return await reader.ReadToEndAsync();
    }

    /// <summary>
    /// Imports the file and returns the run with the codes and messages of its issues. Warnings that every file gets are left out.
    /// </summary>
    public async Task<(ProductSyncRunDto Run, List<ProductSyncIssueDto> Issues)> ImportAsync(
        string csv, ProductSyncProfile profile = ProductSyncProfile.ShopifyStrict)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var service = CreateService();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var start = await service.StartImportAsync(stream, "products.csv", new StartProductImportDto { Profile = profile, ContinueOnImageFailure = true }, "user", "User");
        start.Success.ShouldBeTrue(string.Join("; ", start.Messages.Select(m => m.Message)));
        (await service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();

        var run = await service.GetRunAsync(start.ResultObject!.Id);
        var issues = await service.GetIssuesAsync(start.ResultObject.Id, null, 1, 500);
        return (run!, issues.Items.Where(i => i.Code is not ("status_ignored" or "missing_title")).ToList());
    }

    /// <summary>
    /// Imports the file on a site that stops while it is busy.
    /// </summary>
    public async Task ImportUntilStoppedAsync(string csv, CancellationToken siteStopping)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var service = CreateService();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var start = await service.StartImportAsync(
            stream, "products.csv", new StartProductImportDto { Profile = ProductSyncProfile.ShopifyStrict, ContinueOnImageFailure = true }, "user", "User");
        start.Success.ShouldBeTrue(string.Join("; ", start.Messages.Select(m => m.Message)));
        (await Record.ExceptionAsync(() => service.TryProcessNextQueuedRunAsync(siteStopping))).ShouldNotBeNull();
    }

    public async Task<Guid> QueueImportAsync(string csv)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var start = await CreateService().StartImportAsync(
            stream, "products.csv", new StartProductImportDto { Profile = ProductSyncProfile.ShopifyStrict, ContinueOnImageFailure = true }, "user", "User");
        start.Success.ShouldBeTrue(string.Join("; ", start.Messages.Select(m => m.Message)));
        return start.ResultObject!.Id;
    }

    public ProductSyncService CreateService()
    {
        var settings = Options.Create(new ProductSyncSettings { MediaImportRootFolderName = "", MaxValidationIssuesReturned = 1000 });
        return new ProductSyncService(
            scopeProvider ?? fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ShopifyCsvMapper(),
            new ShopifyCsvImportValidator(),
            CreateArtifactService(),
            new ProductSyncRunFactory(),
            new ProductSyncIssueFactory(),
            fixture.GetService<IProductService>(),
            fixture.GetService<IProductTypeService>(),
            fixture.GetService<ITaxService>(),
            CreateMediaService(),
            null!,
            new MediaUrlGeneratorCollection(() => [new PathMediaUrlGenerator()]),
            CreateShortStringHelper(),
            Mock.Of<IContentTypeBaseServiceProvider>(),
            CreateHttpClientFactory(),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { WebsiteUrl = WebsiteUrl } }),
            settings,
            NullLogger<ProductSyncService>.Instance)
        {
            HeartbeatInterval = HeartbeatInterval
        };
    }

    private IProductSyncArtifactService CreateArtifactService()
    {
        var artifacts = new Mock<IProductSyncArtifactService>();
        artifacts
            .Setup(a => a.SaveImportArtifactAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns(async (string name, Stream content, CancellationToken ct) =>
            {
                var path = $"{Guid.NewGuid()}/{name}";
                await content.CopyToAsync(_files[path] = new MemoryStream(), ct);
                return (name, path);
            });
        artifacts
            .Setup(a => a.CreateExportArtifactAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string name, CancellationToken _) =>
            {
                await (OnExport?.Invoke() ?? Task.CompletedTask);
                var path = $"{Guid.NewGuid()}/{name}";
                return (name, path, _files[path] = new MemoryStream());
            });
        artifacts
            .Setup(a => a.OpenReadAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? path, CancellationToken _) => new MemoryStream(_files[path!].ToArray()));
        artifacts
            .Setup(a => a.DeleteIfExistsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((string? path, CancellationToken _) => Task.FromResult(_files.Remove(path ?? "")));
        return artifacts.Object;
    }

    private IMediaService CreateMediaService()
    {
        var media = new Mock<IMediaService>();
        media.Setup(m => m.GetById(It.IsAny<Guid>())).Returns((Guid key) =>
        {
            var type = Mock.Of<ISimpleContentType>(t => t.Alias == "Image");
            var item = new Mock<IMedia>();
            item.SetupGet(i => i.ContentType).Returns(type);
            item.Setup(i => i.GetValue<string>("umbracoFile", null, null, false))
                .Returns(MediaPaths.GetValueOrDefault(key, $"/media/{key:N}/picture.png"));
            return item.Object;
        });
        return media.Object;
    }

    private static IShortStringHelper CreateShortStringHelper()
    {
        var helper = new Mock<IShortStringHelper>();
        helper.Setup(h => h.CleanStringForSafeFileName(It.IsAny<string>())).Returns((string name) => name.Replace(' ', '-').ToLowerInvariant());
        return helper.Object;
    }

    private IHttpClientFactory CreateHttpClientFactory()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new FailingHandler(Downloads, OnDownload)));
        return factory.Object;
    }

    private sealed class FailingHandler(List<string> requests, Func<CancellationToken, Task>? onDownload) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add(request.RequestUri!.ToString());
            await (onDownload?.Invoke(cancellationToken) ?? Task.CompletedTask);
            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
        }
    }

    private sealed class PathMediaUrlGenerator : IMediaUrlGenerator
    {
        public bool TryGetMediaPath(string? propertyEditorAlias, object? value, out string? mediaPath)
        {
            mediaPath = value as string;
            return mediaPath != null;
        }
    }
}
