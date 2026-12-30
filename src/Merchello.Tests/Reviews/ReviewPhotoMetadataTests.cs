using System.Text;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Parameters;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.Metadata.Profiles.Iptc;
using SixLabors.ImageSharp.Metadata.Profiles.Xmp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Xunit;

namespace Merchello.Tests.Reviews;

/// <summary>
/// A customer takes a photo at home and adds it to a review. Everybody can download it, so it must not say where that is.
/// </summary>
public sealed class ReviewPhotoMetadataTests : IDisposable
{
    private const string Camera = "Phone of the reviewer";

    private readonly string _root = Directory.CreateTempSubdirectory("merchello-review-photos").FullName;
    private readonly ReviewPhotoService _service;

    public ReviewPhotoMetadataTests()
    {
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(e => e.ContentRootPath).Returns(_root);
        _service = new ReviewPhotoService(environment.Object, NullLogger<ReviewPhotoService>.Instance);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.JPEG")]
    [InlineData("photo.png")]
    [InlineData("photo.webp")]
    public async Task AnUploadedPhotoKeepsItsPictureAndLosesEverythingElse(string fileName)
    {
        var original = await CreatePhotoAsync(fileName, orientation: 6);

        var token = await UploadAsync(original, fileName);

        await ShouldBeCleanAsync(original, token, isTurned: true);
        (await File.ReadAllBytesAsync(GetPath(token))).ShouldBe((await _service.ReadPhotoAsync(token)).ShouldNotBeNull().Content);
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.png")]
    [InlineData("photo.webp")]
    public async Task APhotoThatIsNotTurnedNeedsNoHiddenDataAtAll(string fileName)
    {
        var original = await CreatePhotoAsync(fileName, orientation: 1);

        var token = await UploadAsync(original, fileName);

        using var photo = await ShouldBeCleanAsync(original, token, isTurned: false);
        photo.Metadata.ExifProfile.ShouldBeNull();
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".png")]
    [InlineData(".webp")]
    public async Task APhotoStoredByAnEarlierVersionIsCleanedWhenItIsShown(string extension)
    {
        var original = await CreatePhotoAsync($"photo{extension}", orientation: 6);
        var token = $"{Guid.NewGuid():N}{extension}";
        var storedAt = new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(Path.GetDirectoryName(GetPath(token))!);
        await File.WriteAllBytesAsync(GetPath(token), original);
        File.SetLastWriteTimeUtc(GetPath(token), storedAt);

        // Many shoppers open the product page at the same moment.
        var shown = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => _service.ReadPhotoAsync(token))));

        shown.ShouldAllBe(photo => photo != null && !NamesTheCamera(photo.Value.Content));
        await ShouldBeCleanAsync(original, token, isTurned: true);

        // The stored file is only read: a photo cannot get lost by being shown.
        (await File.ReadAllBytesAsync(GetPath(token))).ShouldBe(original);
        File.GetLastWriteTimeUtc(GetPath(token)).ShouldBe(storedAt);
        Directory.GetFiles(Path.GetDirectoryName(GetPath(token))!).Length.ShouldBe(1);
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.png")]
    [InlineData("photo.webp")]
    public async Task WhatAPhoneAddsAfterThePictureIsRemoved(string fileName)
    {
        // A small copy or a short film behind the picture has its own hidden data.
        var picture = await CreatePhotoAsync(fileName, orientation: 1);
        var original = (byte[])[.. picture, .. await CreatePhotoAsync("copy.jpg", orientation: 1)];

        var token = await UploadAsync(original, fileName);

        await ShouldBeCleanAsync(picture, token, isTurned: false);
    }

    [Fact]
    public async Task TheSmallCopyInTheHeaderOfAJpegIsRemoved()
    {
        // Seven dots, each with a red, a green and a blue part.
        byte[] smallCopy = [0xFF, 0xE0, 0, 37, .. "JFIF\0"u8, 1, 2, 0, 0, 1, 0, 1, 7, 1, .. Encoding.ASCII.GetBytes(Camera)];
        var picture = await CreatePhotoAsync("photo.jpg", orientation: 6);

        var token = await UploadAsync([.. picture[..2], .. smallCopy, .. picture[2..]], "photo.jpg");

        await ShouldBeCleanAsync(picture, token, isTurned: true);
    }

    [Theory]
    [InlineData(new byte[] { 0x00, 0x41 })]
    [InlineData(new byte[] { 0xFF, 0x00 })]
    [InlineData(new byte[] { 0xFF, 0x01 })]
    [InlineData(new byte[] { 0xFF, 0xD3 })]
    [InlineData(new byte[] { 0xFF, 0xD8 })]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF })]
    public async Task WhatStandsBetweenTheSegmentsOfAJpegIsLeftOut(byte[] between)
    {
        // Browsers show such a photo, so it must not disappear, and nothing may slip through behind it.
        byte[] header = [0xFF, 0xE0, 0, 16, .. "JFIF\0"u8, 1, 2, 0, 0, 1, 0, 1, 0, 0];
        var picture = await CreatePhotoAsync("photo.jpg", orientation: 6);

        var token = await UploadAsync([.. picture[..2], .. header, .. between, .. picture[2..]], "photo.jpg");

        await ShouldBeCleanAsync(picture, token, isTurned: true);
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.png")]
    [InlineData("photo.webp")]
    public async Task AFileWithoutAPictureIsRefused(string fileName)
    {
        var photo = await CreatePhotoAsync(fileName, orientation: 1);

        var result = await _service.UploadPhotoAsync(CreateUpload([.. photo.Take(16), .. new byte[200]], fileName));

        result.Success.ShouldBeFalse();
        result.ResultObject.ShouldBeNull();
        Directory.Exists(Path.GetDirectoryName(GetPath("x"))!).ShouldBeFalse();
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.png")]
    [InlineData("photo.webp")]
    public async Task APhotoCutOffAnywhereIsRefusedOrClean(string fileName)
    {
        var photo = await CreatePhotoAsync(fileName, orientation: 6);

        for (var length = 12; length < photo.Length; length += 7)
        {
            var result = await _service.UploadPhotoAsync(CreateUpload(photo[..length], fileName));

            if (result.ResultObject is { } stored)
            {
                NamesTheCamera(await File.ReadAllBytesAsync(GetPath(stored.Token))).ShouldBeFalse();
            }
        }
    }

    private async Task<Image<Rgba32>> ShouldBeCleanAsync(byte[] original, string token, bool isTurned)
    {
        NamesTheCamera(original).ShouldBeTrue();

        var content = (await _service.ReadPhotoAsync(token)).ShouldNotBeNull().Content;

        NamesTheCamera(content).ShouldBeFalse();
        var photo = Image.Load<Rgba32>(content);
        photo.Metadata.XmpProfile.ShouldBeNull();
        photo.Metadata.IptcProfile.ShouldBeNull();
        (photo.Metadata.ExifProfile?.Values.Select(v => v.Tag.ToString()) ?? []).ShouldBe(isTurned ? ["Orientation"] : []);

        using var before = Image.Load<Rgba32>(original);
        before.Mutate(x => x.AutoOrient());
        using var after = photo.Clone(x => x.AutoOrient());
        after.Size.ShouldBe(before.Size);
        after.Width.ShouldBe(isTurned ? 40 : 60);
        for (var y = 0; y < after.Height; y++)
        {
            for (var x = 0; x < after.Width; x++)
            {
                after[x, y].ShouldBe(before[x, y]);
            }
        }

        return photo;
    }

    private static async Task<byte[]> CreatePhotoAsync(string fileName, ushort orientation)
    {
        using var image = new Image<Rgba32>(60, 40);
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                image[x, y] = new Rgba32((byte)(x * 4), (byte)(y * 6), (byte)(x * y % 256));
            }
        }

        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Model, Camera);
        exif.SetValue(ExifTag.Orientation, orientation);
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLatitude, [new Rational(51, 1), new Rational(30, 1), new Rational(26, 1)]);
        image.Metadata.ExifProfile = exif;
        image.Metadata.XmpProfile = new XmpProfile(Encoding.UTF8.GetBytes($"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">{Camera}</x:xmpmeta>"));
        if (!fileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
        {
            var iptc = new IptcProfile();
            iptc.SetValue(IptcTag.City, Camera);
            image.Metadata.IptcProfile = iptc;
        }

        using var stream = new MemoryStream();
        switch (Path.GetExtension(fileName).ToLowerInvariant())
        {
            case ".png":
                await image.SaveAsPngAsync(stream);
                break;
            case ".webp":
                await image.SaveAsWebpAsync(stream, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });
                break;
            default:
                await image.SaveAsJpegAsync(stream);
                break;
        }

        return stream.ToArray();
    }

    private async Task<string> UploadAsync(byte[] photo, string fileName)
    {
        var result = await _service.UploadPhotoAsync(CreateUpload(photo, fileName));
        result.Success.ShouldBeTrue();
        var stored = result.ResultObject.ShouldNotBeNull();
        stored.SizeBytes.ShouldBe(new FileInfo(GetPath(stored.Token)).Length);
        return stored.Token;
    }

    private static UploadReviewPhotoParameters CreateUpload(byte[] photo, string fileName) => new()
    {
        Content = new MemoryStream(photo),
        FileName = fileName,
        ContentType = "application/octet-stream",
        Length = photo.Length,
        MaxSizeMb = 5
    };

    private static bool NamesTheCamera(byte[] photo) => photo.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Camera)) >= 0;

    private string GetPath(string token) => Path.Combine(_root, "App_Data", "Merchello", "ReviewPhotos", token);
}
