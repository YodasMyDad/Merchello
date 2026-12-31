using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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
/// The whole way: a guest puts a bundle with an e-book in the basket, makes the account that downloads need, pays and gets
/// the file. Only the payment gateway, the login and the media storage are stand-ins.
/// </summary>
[Collection("Integration Tests")]
public class BundleDownloadJourneyTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string MediaPath = "/media/abc/book.pdf";
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IMemberManager> _members = new();
    private readonly Mock<ICheckoutMemberService> _accounts;
    private readonly Guid _file = Guid.NewGuid();

    public BundleDownloadJourneyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _accounts = Mock.Get(fixture.GetService<ICheckoutMemberService>());
    }

    public void Dispose()
    {
        _accounts.Reset();
        _fixture.MockHttpContext.HttpContext!.Items.Clear();
    }

    [Theory]
    [InlineData(GuestCheckoutPolicy.AllowGuest)]
    [InlineData(GuestCheckoutPolicy.GuestOnly)]
    [InlineData(GuestCheckoutPolicy.RequireAccount)]
    public async Task Guest_MakesAnAccount_PaysForTheBundle_AndDownloadsItsDigitalPart(GuestCheckoutPolicy policy)
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var settings = (await storeSettings.GetRuntimeSettingsAsync()).Checkout;
        var previous = settings.GuestCheckoutPolicy;
        try
        {
            settings.GuestCheckoutPolicy = policy;
            var shopper = new CheckoutPaymentTestDriver(_fixture, storeSettings, _members.Object);
            shopper.GatewayAnswers(PaymentResult.Completed("pi_1", 30m));
            await shopper.StartCheckoutAsync(await CreateSetAsync());

            var refused = await shopper.OpenPaymentFormAsync();
            refused.Success.ShouldBeFalse();
            refused.ErrorMessage.ShouldNotBeNull().ShouldContain("account");
            (await _fixture.DbContext.Invoices.CountAsync()).ShouldBe(0);

            var memberKey = LetTheShopperMakeAnAccount();
            await shopper.SaveAddressAsync(password: "a-long-password-1");
            SignIn(memberKey);
            var invoice = await shopper.OpenPaymentFormForInvoiceAsync();
            (await Downloads.GetInvoiceDownloadsAsync(invoice.Id)).ShouldBeEmpty();
            (await shopper.SubmitConfirmedPaymentAsync(invoice.Id, "pi_1")).Success.ShouldBeTrue();

            var confirmation = (await _fixture.GetService<ICheckoutService>().GetOrderConfirmationAsync(invoice.Id)).ShouldNotBeNull();
            confirmation.HasDigitalProducts.ShouldBeTrue();
            confirmation.Shipments.ShouldHaveSingleItem("the mug still has to be sent");
            confirmation.DownloadLinks.ShouldHaveSingleItem().RemainingDownloads.ShouldBe(3);
            (await shopper.LoadAsync(invoice.Id)).Orders!.Single().Status.ShouldNotBe(OrderStatus.Completed);

            var link = (await Downloads.GetInvoiceDownloadsAsync(invoice.Id)).ShouldHaveSingleItem();
            var file = (await DownloadAsync(link.Token)).ShouldBeOfType<FileStreamResult>();
            using (var reader = new StreamReader(file.FileStream))
            {
                (await reader.ReadToEndAsync()).ShouldBe("the book");
            }

            _fixture.DbContext.ChangeTracker.Clear();
            (await Downloads.GetInvoiceDownloadsAsync(invoice.Id)).Single().DownloadCount.ShouldBe(1);

            SignOut();
            (await DownloadAsync(link.Token)).ShouldBeOfType<UnauthorizedObjectResult>();
        }
        finally
        {
            settings.GuestCheckoutPolicy = previous;
        }
    }

    private IDigitalProductService Downloads => _fixture.GetService<IDigitalProductService>();

    /// <summary>A mug and an e-book. The e-book has no stock record, as downloads have none.</summary>
    private async Task<Product> CreateSetAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var tax = builder.CreateTaxGroup("Zero", 0m);
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var mug = builder.CreateProduct("Mug", builder.CreateProductRoot("Mug", tax), price: 10m);
        builder.CreateProductWarehouse(mug, warehouse, stock: 10);
        var bookRoot = builder.CreateProductRoot("E-book", tax);
        bookRoot.IsDigitalProduct = true;
        bookRoot.SetDigitalFileIds([_file.ToString()]);
        bookRoot.SetMaxDownloadsPerLink(3);
        var book = builder.CreateProduct("E-book", bookRoot, price: 10m);
        var setRoot = builder.CreateProductRoot("Set", tax);
        builder.AddWarehouseToProductRoot(setRoot, warehouse);
        var set = builder.CreateProduct("Set", setRoot, price: 30m);
        await builder.SaveChangesAsync();
        await new BundleTestCatalog(_fixture).SaveBundleAsync(set, (mug, 1), (book, 1));
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Products.AsNoTracking().Include(p => p.ProductRoot).SingleAsync(p => p.Id == set.Id);
    }

    private Guid LetTheShopperMakeAnAccount()
    {
        var memberKey = Guid.NewGuid();
        _accounts
            .Setup(a => a.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(memberKey);
        return memberKey;
    }

    private void SignIn(Guid memberKey)
    {
        var member = new Mock<MemberIdentityUser>();
        member.Object.Key = memberKey;
        _members.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(member.Object);
        _accounts.Setup(a => a.GetCurrentMemberKeyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(memberKey);
        _fixture.MockHttpContext.HttpContext!.Items.Clear(); // The next request
    }

    private void SignOut() => _members.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync((MemberIdentityUser?)null);

    private Task<IActionResult> DownloadAsync(string token)
    {
        var media = new Mock<IMedia>();
        media.Setup(m => m.GetValue<string>("umbracoFile", null, null, false)).Returns(MediaPath);
        var storage = new Mock<IFileSystem>();
        storage.Setup(s => s.FileExists(MediaPath)).Returns(true);
        storage.Setup(s => s.OpenFile(MediaPath)).Returns(new MemoryStream(Encoding.UTF8.GetBytes("the book")));
        return new DownloadsController(
            Downloads,
            Mock.Of<IMediaService>(m => m.GetById(_file) == media.Object),
            _fixture.GetService<ICustomerService>(),
            _fixture.GetService<IInvoiceService>(),
            _members.Object,
            Mock.Of<IWebHostEnvironment>(e => e.WebRootPath == Path.GetTempPath()),
            mediaFileManager: new MediaFileManager(
                storage.Object,
                Mock.Of<IMediaPathScheme>(),
                NullLogger<MediaFileManager>.Instance,
                Mock.Of<IShortStringHelper>(),
                Mock.Of<IServiceProvider>(),
                new Lazy<ICoreScopeProvider>(() => Mock.Of<ICoreScopeProvider>()))).Download(token, CancellationToken.None);
    }
}
