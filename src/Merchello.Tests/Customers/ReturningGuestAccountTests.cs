using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Tests.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// Somebody who ordered as a guest before asks for an account at checkout. The address is not proven, so the account comes
/// with a link in an email. The answer in the browser is the same for every address that cannot get a new account.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class ReturningGuestAccountTests(MerchelloHttpFixture site)
{
    private const string Password = "Aa1!password-of-the-shopper";

    [Fact]
    public async Task GuestWithEarlierOrders_GetsALinkByEmail_AndNoAccountYet()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        Customer customer = null!;
        await site.SeedAsync(data =>
        {
            customer = data.CreateCustomer(email);
            data.CreateInvoice(customer: customer);
        });

        var answer = await AskForAccountAsync(email);
        answer.ShouldContain("please contact us", Case.Insensitive, "this shop has no email templates, so nothing was sent");

        await using var services = site.Services.CreateAsyncScope();
        var stored = (await services.ServiceProvider.GetRequiredService<ICustomerService>().GetByIdAsync(customer.Id)).ShouldNotBeNull();
        stored.ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.CustomerAccountActivationNonceHash);
        stored.MemberKey.ShouldBeNull();
        var members = services.ServiceProvider.GetRequiredService<IMemberManager>();
        (await members.FindByEmailAsync(email)).ShouldBeNull();

        var memberEmail = $"{Guid.NewGuid():N}@example.com";
        (await members.CreateAsync(MemberIdentityUser.CreateNew(memberEmail, memberEmail, "Member", isApproved: true, "Ann"), "Aa1!another-password"))
            .Succeeded.ShouldBeTrue();
        (await AskForAccountAsync(memberEmail)).ShouldBe(answer, "the answer must not say which addresses have an account");
    }

    private async Task<string> AskForAccountAsync(string email)
    {
        Product product = null!;
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            data.AddServiceRegion(warehouse, "GB");
            data.CreateShippingOption("Delivery", warehouse, fixedCost: 0m);
            product = data.CreateProduct(price: 10m);
            data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
            data.CreateProductWarehouse(product, warehouse, stock: 100);
        });
        using var shopper = site.CreateStorefrontClient();
        await PostAsync(shopper, "storefront/basket/add", new { productId = product.Id, quantity = 1 });
        await PostAsync(shopper, "checkout/initialize", new { countryCode = "GB", autoSelectShipping = true, email });
        var address = new { name = "Jo", addressOne = "1 Test Street", townCity = "London", postalCode = "SW1A 1AA", countryCode = "GB", phone = "02079460000", email };
        var saved = await PostAsync(shopper, "checkout/addresses", new { email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true, password = Password });
        return saved.GetProperty("warnings").EnumerateArray().Single().GetString()!;
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync($"/api/merchello/{path}", body);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{path}: {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }
}
