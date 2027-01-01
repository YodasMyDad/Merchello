using System.Text;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reviews;

/// <summary>
/// Photos of customers that a review import put in the media library. Everybody can download them.
/// </summary>
[Collection("Integration Tests")]
public class ImportedReviewPhotoServiceTests
{
    private const string Camera = "Phone of the reviewer";
    private const string Email = "jo@example.com";

    private delegate bool TryGetMediaPath(string? alias, object? value, out string? path);

    private readonly ServiceTestFixture _fixture;
    private readonly DefaultShortStringHelper _names = new(new DefaultShortStringHelperConfig().WithDefault(new RequestHandlerSettings()));
    private readonly Dictionary<string, byte[]> _files = [];
    private readonly Dictionary<Guid, IMedia> _library = [];
    private readonly Dictionary<string, string> _keyValues = [];
    private readonly Mock<IFileSystem> _fileSystem = new();
    private readonly Mock<IMediaService> _media = new();
    private readonly ImportedReviewPhotoService _photos;

    public ImportedReviewPhotoServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();

        _fileSystem.Setup(f => f.GetRelativePath(It.IsAny<string>())).Returns((string url) => url["/media/".Length..]);
        _fileSystem.Setup(f => f.FileExists(It.IsAny<string>())).Returns((string path) => _files.ContainsKey(path));
        _fileSystem.Setup(f => f.OpenFile(It.IsAny<string>())).Returns((string path) => new MemoryStream(_files[path]));
        _fileSystem.Setup(f => f.AddFile(It.IsAny<string>(), It.IsAny<Stream>(), true)).Callback((string path, Stream content, bool _) =>
        {
            using var copy = new MemoryStream();
            content.CopyTo(copy);
            _files[path] = copy.ToArray();
        });
        _media.Setup(m => m.GetById(It.IsAny<Guid>())).Returns((Guid key) => _library.GetValueOrDefault(key));
        _media.Setup(m => m.Delete(It.IsAny<IMedia>(), It.IsAny<int>())).Returns((IMedia media, int _) =>
        {
            _library.Remove(media.Key);
            return Attempt.Succeed<OperationResult?>(null);
        });
        var urls = new Mock<IMediaUrlGenerator>();
        urls.Setup(u => u.TryGetMediaPath(It.IsAny<string>(), It.IsAny<object>(), out It.Ref<string?>.IsAny))
            .Returns(new TryGetMediaPath((string? _, object? value, out string? path) => (path = value as string) != null));
        var keyValues = new Mock<IKeyValueService>();
        keyValues.Setup(k => k.GetValue(It.IsAny<string>())).Returns((string key) => _keyValues.GetValueOrDefault(key));
        keyValues.Setup(k => k.SetValue(It.IsAny<string>(), It.IsAny<string>())).Callback((string key, string value) => _keyValues[key] = value);

        _photos = new ImportedReviewPhotoService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IReviewPhotoService>(),
            _media.Object,
            new MediaFileManager(_fileSystem.Object, Mock.Of<IMediaPathScheme>(), NullLogger<MediaFileManager>.Instance, _names, Mock.Of<IServiceProvider>(), null!),
            new MediaUrlGeneratorCollection(() => [urls.Object]),
            keyValues.Object,
            NullLogger<ImportedReviewPhotoService>.Instance);
    }

    [Fact]
    public async Task HiddenData_IsTakenOutOfPhotosThatAnEarlierVersionImported_Once()
    {
        var photo = AddToLibrary("scarf.jpg", await CreatePhotoAsync());
        var notAPhoto = AddToLibrary("broken.jpg", [1, 2, 3]);
        var withoutFile = AddToLibrary("lost.jpg", null);
        var pictureOfTheShop = AddToLibrary("shop.jpg", await CreatePhotoAsync());
        await AddReviewAsync(null, photo, notAPhoto, withoutFile, Guid.NewGuid());

        (await _photos.RemoveHiddenDataOnceAsync()).ShouldBe(1);

        HasHiddenData("scarf.jpg").ShouldBeFalse();
        using (var image = Image.Load(_files["scarf.jpg"]))
        {
            (image.Width, image.Height).ShouldBe((6, 4));
        }

        _files["broken.jpg"].ShouldBe([1, 2, 3]);
        HasHiddenData("shop.jpg").ShouldBeTrue("no review shows it");
        _library.ShouldContainKey(pictureOfTheShop);

        _fileSystem.Invocations.Clear();
        (await _photos.RemoveHiddenDataOnceAsync()).ShouldBe(0);
        _fileSystem.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task PhotoThatCannotBeRead_IsTriedAgain_AndTheOthersAreCleaned()
    {
        var locked = AddToLibrary("locked.jpg", await CreatePhotoAsync());
        var photo = AddToLibrary("scarf.jpg", await CreatePhotoAsync());
        await AddReviewAsync(null, locked, photo);
        var isLocked = true;
        _fileSystem.Setup(f => f.OpenFile("locked.jpg"))
            .Returns(() => isLocked ? throw new IOException("in use") : new MemoryStream(_files["locked.jpg"]));

        (await _photos.RemoveHiddenDataOnceAsync()).ShouldBe(1);
        HasHiddenData("scarf.jpg").ShouldBeFalse();
        HasHiddenData("locked.jpg").ShouldBeTrue();

        isLocked = false;
        (await _photos.RemoveHiddenDataOnceAsync()).ShouldBe(1);
        HasHiddenData("locked.jpg").ShouldBeFalse();
    }

    [Fact]
    public async Task CleanUpJob_CleansThem_AlsoWithoutUploadedPhotos()
    {
        await AddReviewAsync(null, AddToLibrary("scarf.jpg", await CreatePhotoAsync()));
        await using var services = new ServiceCollection()
            .AddSingleton(Mock.Of<IReviewPhotoService>())
            .AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>())
            .AddSingleton<IImportedReviewPhotoService>(_photos)
            .BuildServiceProvider();
        using var job = new ReviewPhotoCleanupJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IRuntimeState>(),
            Mock.Of<IServerRoleAccessor>(),
            Mock.Of<ISeedDataInstallationState>(),
            NullLogger<ReviewPhotoCleanupJob>.Instance);

        await job.RunCleanupCycleAsync(CancellationToken.None);

        HasHiddenData("scarf.jpg").ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PhotosOfARemovedCustomer_LeaveTheMediaLibrary_UnlessAnotherReviewShowsThem(bool isErased)
    {
        var customer = await AddCustomerAsync();
        var photo = AddToLibrary("scarf.jpg", await CreatePhotoAsync());
        var shared = AddToLibrary("shared.jpg", await CreatePhotoAsync());
        await AddReviewAsync(customer, photo, shared);
        await AddReviewAsync(null, shared);

        if (isErased)
        {
            (await EraseAsync(customer, _photos)).ExternalProcessorChecklist.ShouldBeEmpty();
        }
        else
        {
            await using var services = new ServiceCollection().AddSingleton<IImportedReviewPhotoService>(_photos).BuildServiceProvider();
            var deleted = await new CustomerService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<CustomerFactory>(),
                _fixture.GetService<IMerchelloNotificationPublisher>(),
                NullLogger<CustomerService>.Instance,
                services).DeleteAsync(customer.Id);
            deleted.Success.ShouldBeTrue(deleted.Messages.FirstOrDefault()?.Message);
        }

        _library.Keys.ShouldBe([shared]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PhotoOfAnErasedCustomerThatStays_IsReportedToStaff(bool isRefused)
    {
        var customer = await AddCustomerAsync();
        var photo = AddToLibrary("scarf.jpg", await CreatePhotoAsync());
        await AddReviewAsync(customer, photo);
        _media.Setup(m => m.Delete(It.IsAny<IMedia>(), It.IsAny<int>()))
            .Returns(() => isRefused ? Attempt.Fail<OperationResult?>(null) : throw new IOException("in use"));

        var result = await EraseAsync(customer, _photos);

        result.ExternalProcessorChecklist.ShouldHaveSingleItem().ExternalReference.ShouldBe(photo.ToString());
    }

    private async Task<CustomerErasureResultDto> EraseAsync(Customer customer, IImportedReviewPhotoService photos)
    {
        var erased = await new CustomerPrivacyService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<CustomerPrivacyService>.Instance,
            reviewPhotoService: _fixture.GetService<IReviewPhotoService>(),
            importedReviewPhotoService: photos).EraseCustomerAsync(new EraseCustomerParameters
            {
                CustomerId = customer.Id,
                ActorUserEmail = "dpo@example.test",
                Reason = "Request of the customer"
            });
        erased.Success.ShouldBeTrue(erased.Messages.FirstOrDefault()?.Message);
        return erased.ResultObject.ShouldNotBeNull();
    }

    private async Task<Customer> AddCustomerAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer(Email, "Jo", "Reviewer");
        await data.SaveChangesAsync();
        return customer;
    }

    private async Task AddReviewAsync(Customer? customer, params Guid[] mediaKeys)
    {
        var data = _fixture.CreateDataBuilder();
        var product = data.CreateProductRoot($"Scarf {Guid.NewGuid():N}", data.CreateTaxGroup("Standard", 20m));
        await data.SaveChangesAsync();
        _fixture.DbContext.ProductReviews.Add(_fixture.GetService<ReviewFactory>().CreateReview(
            productRootId: product.Id,
            authorName: "Jo Reviewer",
            rating: 5,
            body: "Warm.",
            authorEmail: customer?.Email,
            customerId: customer?.Id,
            status: ReviewStatus.Approved,
            photosJson: _fixture.GetService<IReviewPhotoService>().SerializePhotos(
                [.. mediaKeys.Select(key => new ReviewPhotoDescriptor { Id = key.ToString("N"), MediaKey = key, AltText = "Jo Reviewer review photo" })])));
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Guid AddToLibrary(string file, byte[]? content)
    {
        var type = new MediaType(_names, -1) { Alias = Umbraco.Cms.Core.Constants.Conventions.MediaTypes.Image };
        type.AddPropertyType(new PropertyType(
            _names,
            Umbraco.Cms.Core.Constants.PropertyEditors.Aliases.UploadField,
            ValueStorageType.Ntext,
            Umbraco.Cms.Core.Constants.Conventions.Media.File));
        var media = new Media(file, -1, type) { Key = Guid.NewGuid() };
        media.SetValue(Umbraco.Cms.Core.Constants.Conventions.Media.File, $"/media/{file}");
        _library[media.Key] = media;
        if (content != null)
        {
            _files[file] = content;
        }

        return media.Key;
    }

    private bool HasHiddenData(string file) => Encoding.Latin1.GetString(_files[file]).Contains(Camera, StringComparison.Ordinal);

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
}
