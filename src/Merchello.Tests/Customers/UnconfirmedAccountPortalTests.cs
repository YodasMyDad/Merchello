using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Services;
using Merchello.Tests.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// The account portal of a member who did not confirm their address, with a real site, its members and its database.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class UnconfirmedAccountPortalTests(MerchelloHttpFixture site)
{
    private const string OldPassword = "Aa1!old-password-of-the-member";
    private const string NewPassword = "Aa1!new-password-of-the-member";
    private const string Account = "/api/merchello/account";
    private const string Confirmation = "/api/merchello/checkout/confirmation";

    [Fact]
    public async Task OrderPlacedWithoutSigningIn_IsNowhereInThePortal_UntilAPasswordResetByEmail()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        var memberKey = await RegisterAsync(email);
        var customer = await SeedCustomerAsync(email, memberKey);
        var (_, ownReturn) = await SeedOrderAsync(customer, isPlacedWithoutAccount: false);
        var (hidden, hiddenReturn) = await SeedOrderAsync(customer, isPlacedWithoutAccount: true);
        using var squatter = await SignInAsync(email, OldPassword);

        await ShouldSeeAsync(squatter, orders: 1, isConfirmed: false);
        (await GetStatusAsync(squatter, $"{Account}/returns/{ownReturn}")).ShouldBe(HttpStatusCode.OK);
        foreach (var path in new[] { $"orders/{hidden}", $"orders/{hidden}/invoice-pdf", $"orders/{hidden}/return-eligibility", $"returns/{hiddenReturn}" })
        {
            (await GetStatusAsync(squatter, $"{Account}/{path}")).ShouldBe(HttpStatusCode.NotFound, path);
        }

        (await GetStatusAsync(squatter, $"/api/merchello/downloads/invoice/{hidden}")).ShouldNotBe(HttpStatusCode.OK);

        await ResetPasswordAsync(email);

        // Umbraco ends the session of whoever was signed in before the reset later, and it still proves nothing.
        using (var profile = await squatter.GetAsync($"{Account}/profile"))
        {
            if (profile.StatusCode != HttpStatusCode.Unauthorized)
            {
                await ShouldSeeAsync(squatter, orders: 1, isConfirmed: false);
            }
        }

        using var owner = await SignInAsync(email, NewPassword);
        await ShouldSeeAsync(owner, orders: 2, isConfirmed: true);
        (await GetStatusAsync(owner, $"{Account}/orders/{hidden}")).ShouldBe(HttpStatusCode.OK);
        (await GetStatusAsync(owner, $"{Account}/returns/{hiddenReturn}")).ShouldBe(HttpStatusCode.OK);
        (await GetStatusAsync(owner, $"/api/merchello/downloads/invoice/{hidden}")).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task MemberWithoutACustomerRecord_GetsTheOneWithTheSameAddress_AfterAPasswordResetByEmail()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        await RegisterAsync(email);
        await SeedOrderAsync(await SeedCustomerAsync(email, memberKey: null), isPlacedWithoutAccount: false);
        using (var before = await SignInAsync(email, OldPassword))
        {
            // Not 401: signing in again would not help.
            using var profile = await before.GetAsync($"{Account}/profile");
            profile.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await profile.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe("no_customer");
            (await GetStatusAsync(before, $"{Account}/orders")).ShouldBe(HttpStatusCode.NotFound);
            using var sent = await before.PostAsync($"{Account}/confirm-email", null);
            sent.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (var stranger = site.CreateStorefrontClient())
        {
            (await GetStatusAsync(stranger, $"{Account}/profile")).ShouldBe(HttpStatusCode.Unauthorized);
            using var refused = await stranger.PostAsync($"{Account}/confirm-email", null);
            refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        await ResetPasswordAsync(email);

        using var owner = await SignInAsync(email, NewPassword);
        await ShouldSeeAsync(owner, orders: 1, isConfirmed: true);
    }

    [Fact]
    public async Task SubscriptionOfSuchAnOrder_CannotBeSeenOrChanged_UntilTheAddressIsConfirmed()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        var customer = await SeedCustomerAsync(email, await RegisterAsync(email));
        var own = await SeedSubscriptionAsync(customer, (await SeedOrderAsync(customer, isPlacedWithoutAccount: false)).InvoiceId);
        var hidden = await SeedSubscriptionAsync(customer, (await SeedOrderAsync(customer, isPlacedWithoutAccount: true)).InvoiceId);
        using var squatter = await SignInAsync(email, OldPassword);

        (await GetSubscriptionIdsAsync(squatter)).ShouldBe([own]);
        (await GetStatusAsync(squatter, $"{Account}/subscriptions/{own}")).ShouldBe(HttpStatusCode.OK);
        (await GetStatusAsync(squatter, $"{Account}/subscriptions/{hidden}")).ShouldBe(HttpStatusCode.NotFound);
        var address = new { name = "Me", addressOne = "9 My Street", townCity = "London", postalCode = "N1 1AA", countryCode = "GB" };
        (HttpMethod Method, string Action, object Body)[] actions =
        [
            (HttpMethod.Post, "pause", new { }),
            (HttpMethod.Post, "resume", new { }),
            (HttpMethod.Post, "skip", new { }),
            (HttpMethod.Post, "portal", new { }),
            (HttpMethod.Put, "shipping-address", new { shippingAddress = address }),
            (HttpMethod.Put, "quantity", new { quantity = 2 }),
            (HttpMethod.Put, "payment-method", new { savedPaymentMethodId = Guid.NewGuid() }),
            (HttpMethod.Post, "cancel", new { cancelAtPeriodEnd = false })
        ];
        foreach (var (method, action, body) in actions)
        {
            (await SendAsync(squatter, method, $"{Account}/subscriptions/{hidden}/{action}", body)).ShouldBe(HttpStatusCode.NotFound, action);
            (await SendAsync(squatter, method, $"{Account}/subscriptions/{own}/{action}", body)).ShouldNotBe(HttpStatusCode.NotFound, action);
        }

        await ResetPasswordAsync(email);

        using var owner = await SignInAsync(email, NewPassword);
        (await GetSubscriptionIdsAsync(owner)).ShouldBe([own, hidden], ignoreOrder: true);
        var detail = await owner.GetFromJsonAsync<JsonElement>($"{Account}/subscriptions/{hidden}");
        detail.GetProperty("quantity").GetInt32().ShouldBe(1);
        (await SendAsync(owner, HttpMethod.Post, $"{Account}/subscriptions/{hidden}/cancel", new { cancelAtPeriodEnd = false })).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ConfirmationPage_IsForTheBrowserThatPlacedTheOrder_NotForTheUnconfirmedAccount()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        var customer = await SeedCustomerAsync(email, await RegisterAsync(email));
        var (own, _) = await SeedOrderAsync(customer, isPlacedWithoutAccount: false);
        var (hidden, _) = await SeedOrderAsync(customer, isPlacedWithoutAccount: true);
        using var squatter = await SignInAsync(email, OldPassword);

        (await GetStatusAsync(squatter, $"{Confirmation}/{own}")).ShouldBe(HttpStatusCode.OK);
        (await GetStatusAsync(squatter, $"{Confirmation}/{hidden}")).ShouldBe(HttpStatusCode.Forbidden);

        using var buyer = site.CreateStorefrontClient();
        (await GetStatusAsync(buyer, $"{Confirmation}/{hidden}")).ShouldBe(HttpStatusCode.Forbidden);
        var token = ConfirmationTokenHelper.CreateToken(site.Services.GetRequiredService<IDataProtectionProvider>(), hidden);
        foreach (var (browser, name) in new[] { (buyer, "buyer"), (squatter, "account") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Confirmation}/{hidden}");
            request.Headers.Add("Cookie", $"{Constants.Cookies.ConfirmationToken}={Uri.EscapeDataString(token)}");
            using var response = await browser.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{name}: {await response.Content.ReadAsStringAsync()}");
        }

        await ResetPasswordAsync(email);
        using var owner = await SignInAsync(email, NewPassword);
        (await GetStatusAsync(owner, $"{Confirmation}/{hidden}")).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CreditOfTheCustomer_IsToldOnlyToAConfirmedAccount()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        var memberKey = await RegisterAsync(email);
        await site.SeedAsync(data =>
        {
            var customer = data.CreateCustomer(email);
            customer.MemberKey = memberKey;
            customer.HasAccountTerms = true;
            customer.PaymentTermsDays = 30;
            customer.CreditLimit = 100m;
        });
        using (var squatter = await SignInAsync(email, OldPassword))
        {
            (await HasCreditLimitAsync(squatter)).ShouldBeFalse();
        }

        await ResetPasswordAsync(email);

        using var owner = await SignInAsync(email, NewPassword);
        (await HasCreditLimitAsync(owner)).ShouldBeTrue();

        async Task<bool> HasCreditLimitAsync(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/merchello/checkout/credit-check", new { email });
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hasCreditLimit").GetBoolean();
        }
    }

    [Fact]
    public async Task ConfirmationLink_IsNotOffered_WhenTheMemberSignsInWithAnotherAddress()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        var memberKey = await RegisterAsync(email);
        await SeedCustomerAsync($"{Guid.NewGuid():N}@example.com", memberKey);
        var sameEmail = $"{Guid.NewGuid():N}@example.com";
        await SeedCustomerAsync(sameEmail, await RegisterAsync(sameEmail));

        using var other = await SignInAsync(email, OldPassword);
        using var same = await SignInAsync(sameEmail, OldPassword);

        (await other.GetFromJsonAsync<JsonElement>($"{Account}/profile")).GetProperty("canConfirmEmail").GetBoolean().ShouldBeFalse();
        (await same.GetFromJsonAsync<JsonElement>($"{Account}/profile")).GetProperty("canConfirmEmail").GetBoolean().ShouldBeTrue();
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<List<Guid>> GetSubscriptionIdsAsync(HttpClient client) =>
        [.. (await client.GetFromJsonAsync<JsonElement>($"{Account}/subscriptions")).EnumerateArray().Select(s => s.GetProperty("id").GetGuid())];

    private async Task<Guid> SeedSubscriptionAsync(Customer customer, Guid invoiceId)
    {
        Core.Products.Models.Product product = null!;
        await site.SeedAsync(data => product = data.CreateProduct());
        var subscription = new Subscription
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Monthly",
            PaymentProviderAlias = "manual",
            ProviderSubscriptionId = $"sub_{Guid.NewGuid():N}",
            Status = SubscriptionStatus.Active,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 20m,
            CurrencyCode = "GBP"
        };
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        await scope.ExecuteWithContextAsync<Task>(async db =>
        {
            db.Subscriptions.Add(subscription);
            db.SubscriptionInvoices.Add(new SubscriptionInvoice
            {
                SubscriptionId = subscription.Id, InvoiceId = invoiceId, PeriodStart = DateTime.UtcNow, PeriodEnd = DateTime.UtcNow.AddMonths(1)
            });
            await db.SaveChangesAsync();
        });
        scope.Complete();
        return subscription.Id;
    }

    private static async Task ShouldSeeAsync(HttpClient shopper, int orders, bool isConfirmed)
    {
        var profile = await shopper.GetFromJsonAsync<JsonElement>($"{Account}/profile");
        profile.GetProperty("orderCount").GetInt32().ShouldBe(orders);
        profile.GetProperty("totalSpent").GetDecimal().ShouldBe(orders * 100m);
        profile.GetProperty("isEmailConfirmed").GetBoolean().ShouldBe(isConfirmed);
        var history = await shopper.GetFromJsonAsync<JsonElement>($"{Account}/orders");
        history.GetProperty("totalOrders").GetInt32().ShouldBe(orders);
        history.GetProperty("orders").GetArrayLength().ShouldBe(orders);
        using var returns = await shopper.GetAsync($"{Account}/returns");
        returns.Headers.GetValues("X-Total-Count").ShouldBe([orders.ToString()]);
        (await returns.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength().ShouldBe(orders);
        (await shopper.GetFromJsonAsync<JsonElement>($"{Account}/downloads")).GetArrayLength().ShouldBe(orders);
        (await shopper.GetFromJsonAsync<JsonElement>("/api/merchello/downloads/customer")).GetArrayLength().ShouldBe(orders);
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return response.StatusCode;
    }

    private async Task<Guid> RegisterAsync(string email) => await UseMembersAsync(async members =>
    {
        var member = MemberIdentityUser.CreateNew(email, email, "Member", isApproved: true, "Ann");
        (await members.CreateAsync(member, OldPassword)).Succeeded.ShouldBeTrue();
        return member.Key;
    });

    private async Task<Customer> SeedCustomerAsync(string email, Guid? memberKey)
    {
        Customer customer = null!;
        await site.SeedAsync(data =>
        {
            customer = data.CreateCustomer(email);
            customer.MemberKey = memberKey;
        });
        return customer;
    }

    private async Task<(Guid InvoiceId, Guid ReturnId)> SeedOrderAsync(Customer customer, bool isPlacedWithoutAccount)
    {
        Core.Accounting.Models.Invoice invoice = null!;
        var storeCurrency = await GetStoreCurrencyAsync();
        var storeId = await GetStoreIdAsync();
        await site.SeedAsync(data =>
        {
            invoice = data.CreateInvoice(customer: customer);
            invoice.StoreId = storeId;
            invoice.StoreCurrencyCode = storeCurrency; // The portal adds up orders in the store's currency only
            if (isPlacedWithoutAccount)
            {
                invoice.ExtendedData[Constants.ExtendedDataKeys.PlacedWithoutAccount] = true;
            }
        });
        var orderReturn = new Return { InvoiceId = invoice.Id, CustomerId = customer.Id, RmaNumber = $"RMA-{Guid.NewGuid():N}", CurrencyCode = "GBP" };
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        await scope.ExecuteWithContextAsync<Task>(async db =>
        {
            db.Returns.Add(orderReturn);
            db.DownloadLinks.Add(new DownloadLink
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                CustomerId = customer.Id,
                LineItemId = Guid.NewGuid(),
                MediaId = Guid.NewGuid().ToString(),
                FileName = "book.pdf",
                Token = Guid.NewGuid().ToString("N"),
                DateCreated = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        });
        scope.Complete();
        return (invoice.Id, orderReturn.Id);
    }

    private async Task<Guid> GetStoreIdAsync()
    {
        await using var services = site.Services.CreateAsyncScope();
        var stores = services.ServiceProvider.GetRequiredService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        return (await stores.GetDefaultStoreAsync())!.Id;
    }

    private async Task<string> GetStoreCurrencyAsync()
    {
        await using var services = site.Services.CreateAsyncScope();
        return (await services.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode;
    }

    private async Task<T> UseMembersAsync<T>(Func<IMemberManager, Task<T>> use)
    {
        await using var services = site.Services.CreateAsyncScope();
        return await use(services.ServiceProvider.GetRequiredService<IMemberManager>());
    }

    private async Task ResetPasswordAsync(string email)
    {
        var token = await UseMembersAsync(async members =>
            await members.GeneratePasswordResetTokenAsync((await members.FindByEmailAsync(email))!));
        using var client = site.CreateStorefrontClient();
        using var response = await client.PostAsJsonAsync("/api/merchello/checkout/reset-password", new { email, token, newPassword = NewPassword });
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("success").GetBoolean().ShouldBeTrue();
    }

    private async Task<HttpClient> SignInAsync(string email, string password)
    {
        var client = site.CreateStorefrontClient();
        using var response = await client.PostAsJsonAsync("/api/merchello/checkout/sign-in", new { email, password });
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("success").GetBoolean().ShouldBeTrue();
        return client;
    }
}
