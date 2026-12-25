using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Services;
using Merchello.Tests.DraftOrders;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Web.Common.Security;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// SQL Server says that jo@straße.example is jo@strasse.example, and it allows one customer for both. They are the
/// addresses of two people: both can order, and neither gets anything of the other.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class LookAlikeAddressTests(SqlServerFixture sql)
{
    private const string Strasse = "jo@strasse.example";
    private const string Straße = "jo@straße.example";

    [SqlServerTheory]
    [InlineData(Strasse, Straße, true)]
    [InlineData(Straße, Strasse, true)]
    [InlineData(Strasse, Straße, false)]
    [InlineData(Strasse, "JO@strasse.example", true)] // Control: the same address
    public async Task Guest_CanOrder_AndGetsNothingOfTheCustomerWithALookAlikeAddress(string recordEmail, string typedEmail, bool hasAccount)
    {
        var isSameAddress = string.Equals(recordEmail, typedEmail, StringComparison.OrdinalIgnoreCase);
        var fixture = sql.ResetServices();
        var customer = await SeedCustomerAsync(fixture, recordEmail, hasAccount ? Guid.NewGuid() : null);

        var invoice = await CheckOutAsGuestAsync(fixture, typedEmail);

        await using var db = fixture.CreateDbContext();
        var stored = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        stored.CustomerId.ShouldBe(customer.Id);
        (await IsHiddenAsync(fixture, stored, isConfirmed: true)).ShouldBe(!isSameAddress, "confirming one address proves nothing about the other");
        stored.Notes.Count(n => !n.VisibleToCustomer && n.Description!.Contains(typedEmail) && n.Description.Contains(recordEmail))
            .ShouldBe(isSameAddress ? 0 : 1);
        var record = await db.Customers.AsNoTracking().SingleAsync();
        record.Email.ShouldBe(recordEmail);
        record.AcceptsMarketing.ShouldBe(isSameAddress);
        record.FirstName.ShouldBeNull();
    }

    [SqlServerTheory]
    [InlineData(Straße, false)]
    [InlineData(Strasse, true)] // Control
    public async Task OrderEnteredByStaff_UsesTheTermsOfTheExactCustomerOnly(string typedEmail, bool usesTerms)
    {
        var fixture = sql.ResetServices();
        await SeedCustomerAsync(fixture, Strasse, Guid.NewGuid());

        var created = await fixture.GetService<IInvoiceService>().CreateManualOrderAsync(
            new CreateManualOrderDto
            {
                BillingAddress = new AddressDto { Name = "Jo", Email = typedEmail, AddressOne = "1 High Street", TownCity = "London", PostalCode = "N1 1AA", CountryCode = "GB" }
            },
            authorId: null,
            authorName: "Staff");

        created.Success.ShouldBeTrue(created.ErrorMessage);
        await using var db = fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == created.Data!.InvoiceId);
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.IsTaxExempt).ShouldBe(usesTerms);
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.TaxExemptionNumber).ShouldBe(usesTerms);
        invoice.DueDate.HasValue.ShouldBe(usesTerms);
        (await IsHiddenAsync(fixture, invoice, isConfirmed: true)).ShouldBe(!usesTerms);
    }

    /// <summary>The same for a draft order that staff did not give to a customer.</summary>
    [SqlServerTheory]
    [InlineData(Straße, false)]
    [InlineData(Strasse, true)] // Control
    public async Task ConvertedDraftOrder_UsesTheTermsOfTheExactCustomerOnly(string typedEmail, bool usesTerms)
    {
        var fixture = sql.ResetServices();
        var customer = await SeedCustomerAsync(fixture, Strasse, Guid.NewGuid());
        await using (var db = fixture.CreateDbContext())
        {
            await db.Customers.ExecuteUpdateAsync(x => x.SetProperty(c => c.PreferredCulture, "de-DE"));
        }

        using var store = new QuoteStore(fixture);
        var draft = await store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.CustomerEmail = typedEmail);

        var converted = await fixture.GetService<IDraftOrderService>()
            .ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });

        converted.Success.ShouldBeTrue(string.Join("; ", converted.Messages.Select(x => x.Message)));
        await using var read = fixture.CreateDbContext();
        var invoice = await read.Invoices.AsNoTracking().SingleAsync();
        invoice.CustomerId.ShouldBe(customer.Id);
        invoice.DueDate.HasValue.ShouldBe(usesTerms);
        invoice.Culture.ShouldBe(usesTerms ? "de-DE" : null);
    }

    [SqlServerFact]
    public async Task CustomerLookup_FindsOnlyTheExactAddress()
    {
        var fixture = sql.ResetServices();
        var customer = await SeedCustomerAsync(fixture, Strasse, memberKey: null);
        var customers = fixture.GetService<ICustomerService>();

        (await customers.GetByEmailAsync(Straße)).ShouldBeNull();
        (await customers.GetByEmailAsync(" JO@strasse.example ")).ShouldNotBeNull().Id.ShouldBe(customer.Id);
    }

    [SqlServerTheory]
    [InlineData(Straße, false)]
    [InlineData(Strasse, true)] // Control
    public async Task PasswordReset_GivesAMemberOnlyTheCustomerWithExactlyThatAddress(string memberEmail, bool isLinked)
    {
        var fixture = sql.ResetServices();
        var customer = await SeedCustomerAsync(fixture, Strasse, memberKey: null);
        var member = CreateMember(memberEmail);

        (await CreateMemberService(fixture, member).ResetPasswordAsync(
            new ResetPasswordParameters { Email = memberEmail, Token = "ok", NewPassword = "Aa1!aaaaaaaaaa" })).Success.ShouldBeTrue();

        await using var db = fixture.CreateDbContext();
        (await db.Customers.SingleAsync(c => c.Id == customer.Id)).MemberKey.ShouldBe(isLinked ? member.Key : null);
    }

    /// <summary>
    /// Umbraco finds the member in the database too, so it finds the member of another person for a look-alike address.
    /// </summary>
    [SqlServerTheory]
    [InlineData(Straße, false)]
    [InlineData("JO@Strasse.example", true)]
    public async Task PasswordResetEmail_GoesToTheAddressOfTheMember_AndOnlyWhenItWasAskedForThatAddress(string typedEmail, bool isSent)
    {
        var fixture = sql.ResetServices();
        CustomerPasswordResetRequestedNotification? sent = null;
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<CustomerPasswordResetRequestedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CustomerPasswordResetRequestedNotification, CancellationToken>((notification, _) => sent = notification);

        await CreateMemberService(fixture, CreateMember(Strasse), publisher.Object).InitiatePasswordResetAsync(typedEmail);

        sent?.CustomerEmail.ShouldBe(Strasse);
        (sent != null).ShouldBe(isSent);
    }

    [SqlServerFact]
    public async Task SignInAndNewAccount_DoNotUseTheMemberWithALookAlikeAddress()
    {
        var fixture = sql.ResetServices();
        var service = CreateMemberService(fixture, CreateMember(Strasse));

        (await service.SignInAsync(Straße, "Aa1!aaaaaaaaaa")).Success.ShouldBeFalse();
        (await service.GetMemberKeyByEmailAsync(Straße)).ShouldBeNull();
        (await service.ValidateResetTokenAsync(Straße, "ok")).IsValid.ShouldBeFalse();
    }

    private static async Task<bool> IsHiddenAsync(ServiceTestFixture fixture, Invoice invoice, bool isConfirmed)
    {
        var visibility = new CustomerOrderVisibilityService(
            fixture.CreateScopeProvider(), fixture.GetService<ICustomerService>(), new FakeConfirmedAddresses { IsConfirmed = isConfirmed });
        var isHidden = await visibility.IsHiddenAsync(invoice);
        (await visibility.GetHiddenInvoiceIdsAsync(invoice.CustomerId)).Contains(invoice.Id).ShouldBe(isHidden);
        return isHidden;
    }

    private static async Task<Customer> SeedCustomerAsync(ServiceTestFixture fixture, string email, Guid? memberKey)
    {
        var builder = fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email);
        customer.FirstName = null;
        customer.LastName = null;
        customer.AcceptsMarketing = false;
        customer.MemberKey = memberKey;
        customer.TaxExempt = true;
        customer.TaxExemptionNumber = "EX-1";
        customer.HasAccountTerms = true;
        customer.PaymentTermsDays = 30;
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return customer;
    }

    private static async Task<Invoice> CheckOutAsGuestAsync(ServiceTestFixture fixture, string email)
    {
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Free", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Widget", builder.CreateTaxGroup("VAT", 20m));
        var product = builder.CreateProduct("Widget", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var checkout = fixture.GetService<ICheckoutService>();
        var currency = (await fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;
        var basket = checkout.CreateBasket(currency);
        basket.BillingAddress = CreateAddress(email);
        basket.ShippingAddress = CreateAddress(email);
        await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, 1), "GB");
        await checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });
        var result = await fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(
            basket,
            new CheckoutSession { BasketId = basket.Id, BillingAddress = CreateAddress(email), ShippingAddress = CreateAddress(email), AcceptsMarketing = true });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private static Address CreateAddress(string email) => new()
    {
        Name = "Jo Buyer",
        Email = email,
        AddressOne = "1 High Street",
        TownCity = "London",
        PostalCode = "N1 1AA",
        Country = "United Kingdom",
        CountryCode = "GB"
    };

    private static MemberIdentityUser CreateMember(string email) => new(1) { Key = Guid.NewGuid(), Email = email, UserName = email };

    private static CheckoutMemberService CreateMemberService(
        ServiceTestFixture fixture,
        MemberIdentityUser member,
        IMerchelloNotificationPublisher? publisher = null)
    {
        var members = new Mock<IMemberManager>();
        members.Setup(m => m.FindByEmailAsync(It.IsAny<string>())).ReturnsAsync(member);
        members.Setup(m => m.ValidatePasswordAsync(It.IsAny<string>())).ReturnsAsync(IdentityResult.Success);
        members.Setup(m => m.ResetPasswordAsync(member, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(IdentityResult.Success);
        members.Setup(m => m.GeneratePasswordResetTokenAsync(member)).ReturnsAsync("token");
        members.Setup(m => m.VerifyUserTokenAsync(member, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        members.Setup(m => m.GetRolesAsync(member)).ReturnsAsync([]);
        var signIn = new Mock<IMemberSignInManager>();
        signIn.Setup(s => s.PasswordSignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync(SignInResult.Success);
        return new CheckoutMemberService(
            members.Object,
            signIn.Object,
            Mock.Of<IMemberGroupService>(),
            fixture.GetService<ICustomerService>(),
            new CustomerFactory(),
            publisher ?? Mock.Of<IMerchelloNotificationPublisher>(),
            Options.Create(new MerchelloSettings()),
            Options.Create(new IdentityOptions()),
            new HttpContextAccessor(),
            NullLogger<CheckoutMemberService>.Instance);
    }
}
