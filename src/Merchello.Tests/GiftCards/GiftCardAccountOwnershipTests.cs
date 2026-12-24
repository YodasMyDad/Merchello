using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Services;
using Merchello.Tests.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// Anybody can register somebody else's email address, so a card that was sent to an address only shows up in the account
/// of a member who proved that the address is theirs. Setting a password with an emailed link proves it: the link of a
/// password reset or of an account invitation. With a real site, its members and its database.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class GiftCardAccountOwnershipTests(MerchelloHttpFixture site)
{
    private const string OldPassword = "Aa1!old-password-of-the-member";
    private const string NewPassword = "Aa1!new-password-of-the-member";

    [Fact]
    public async Task CardSentToTheAddress_IsShownAfterAPasswordResetWithTheEmailedLink()
    {
        var (email, _) = await RegisterAsync();
        await SendCardAsync(email);
        using (var shopper = await SignInAsync(email, OldPassword))
        {
            (await CountCardsAsync(shopper)).ShouldBe(0);
        }

        (await ResetPasswordAsync(email, await GetTokenAsync(email))).ShouldBeTrue();

        using (var shopper = await SignInAsync(email, NewPassword))
        {
            (await CountCardsAsync(shopper)).ShouldBe(1);
        }
    }

    [Fact]
    public async Task CardSentToTheAddress_IsShownToAnInvitedCustomerWhoSetsAPassword()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        Customer customer = null!;
        await site.SeedAsync(data => customer = data.CreateCustomer(email));
        await SendCardAsync(email);
        await using (var services = site.Services.CreateAsyncScope())
        {
            // Reads the link instead of the mail.
            var publisher = new Mock<IMerchelloNotificationPublisher>();
            var token = string.Empty;
            publisher
                .Setup(p => p.PublishAsync(It.IsAny<CustomerAccountActivationRequestedNotification>(), It.IsAny<CancellationToken>()))
                .Callback<CustomerAccountActivationRequestedNotification, CancellationToken>((sent, _) => token = sent.ActivationToken);
            var invitations = ActivatorUtilities.CreateInstance<CustomerAccountActivationService>(services.ServiceProvider, publisher.Object);
            (await invitations.SendInvitesAsync(new SendAccountActivationInvitesParameters { CustomerIds = [customer.Id] }))
                .ResultObject.ShouldNotBeNull().SentCount.ShouldBe(1);

            var completed = await services.ServiceProvider.GetRequiredService<ICustomerAccountActivationService>()
                .CompleteActivationAsync(new CompleteAccountActivationParameters { Token = token, NewPassword = NewPassword, SignIn = false });
            completed.Success.ShouldBeTrue(completed.ErrorMessage);
        }

        var key = await UseMembersAsync(async members => (await members.FindByEmailAsync(email))!.Key);
        ReadMember(key)["EmailConfirmedDate"].ShouldNotBeNull();
        using var shopper = await SignInAsync(email, NewPassword);
        (await CountCardsAsync(shopper)).ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasswordReset_ConfirmsTheAddress_AndChangesNothingElse(bool isApproved)
    {
        var (email, key) = await RegisterAsync(isApproved);
        var before = ReadMember(key);
        before["EmailConfirmedDate"].ShouldBeNull();

        (await ResetPasswordAsync(email, "not-the-token")).ShouldBeFalse();
        ReadMember(key).ShouldBe(before);

        (await ResetPasswordAsync(email, await GetTokenAsync(email))).ShouldBeTrue();

        var after = ReadMember(key);
        after["EmailConfirmedDate"].ShouldNotBeNull();
        after.Where(x => x.Value != before[x.Key]).Select(x => x.Key).Order()
            .ShouldBe(["EmailConfirmedDate", "RawPasswordValue", "SecurityStamp"]);
        (await TrySignInAsync(email, OldPassword)).ShouldBeFalse();
        (await TrySignInAsync(email, NewPassword)).ShouldBe(isApproved);
    }

    [Fact]
    public async Task MemberWhoTakesAnotherAddress_DoesNotSeeItsCards()
    {
        var (email, key) = await RegisterAsync();
        (await ResetPasswordAsync(email, await GetTokenAsync(email))).ShouldBeTrue();
        var othersEmail = $"{Guid.NewGuid():N}@example.com";
        await SendCardAsync(othersEmail);
        await UseMembersAsync(async members =>
        {
            var member = (await members.FindByEmailAsync(email))!;
            member.Email = othersEmail;
            (await members.UpdateAsync(member)).Succeeded.ShouldBeTrue();
            return true;
        });

        // Umbraco forgets the confirmation then.
        ReadMember(key)["EmailConfirmedDate"].ShouldBeNull();
        using var shopper = await SignInAsync(othersEmail, NewPassword);
        (await CountCardsAsync(shopper)).ShouldBe(0);
    }

    [Fact]
    public async Task CustomerRecordWithAnotherAddressThanTheMember_DoesNotShowItsCards()
    {
        var othersEmail = $"{Guid.NewGuid():N}@example.com";
        var (email, _, _) = await RegisterCustomerAsync(customerEmail: othersEmail);
        (await ResetPasswordAsync(email, await GetTokenAsync(email))).ShouldBeTrue();
        await SendCardAsync(othersEmail);

        using var shopper = await SignInAsync(email, NewPassword);

        (await CountCardsAsync(shopper)).ShouldBe(0);
    }

    [Fact]
    public async Task CardIssuedToTheCustomer_IsAlwaysShown()
    {
        var (email, _, customerId) = await RegisterCustomerAsync();
        await SendCardAsync(email, customerId);

        using var shopper = await SignInAsync(email, OldPassword);

        (await CountCardsAsync(shopper)).ShouldBe(1);
    }

    private async Task<(string Email, Guid MemberKey)> RegisterAsync(bool isApproved = true)
    {
        var (email, key, _) = await RegisterCustomerAsync(isApproved);
        return (email, key);
    }

    private async Task<(string Email, Guid MemberKey, Guid CustomerId)> RegisterCustomerAsync(
        bool isApproved = true,
        string? customerEmail = null)
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        await using (var services = site.Services.CreateAsyncScope())
        {
            var groups = services.ServiceProvider.GetRequiredService<IMemberGroupService>();
            if (await groups.GetByNameAsync("Trade") == null)
            {
                await groups.CreateAsync(new MemberGroup { Name = "Trade" });
            }
        }

        var key = await UseMembersAsync(async members =>
        {
            var member = MemberIdentityUser.CreateNew(email, email, "Member", isApproved, "Ann");
            (await members.CreateAsync(member, OldPassword)).Succeeded.ShouldBeTrue();
            (await members.AddToRolesAsync(member, ["Trade"])).Succeeded.ShouldBeTrue();
            return member.Key;
        });
        Customer customer = null!;
        await site.SeedAsync(data =>
        {
            customer = data.CreateCustomer(customerEmail ?? email);
            customer.MemberKey = key;
        });
        return (email, key, customer.Id);
    }

    private async Task<T> UseMembersAsync<T>(Func<IMemberManager, Task<T>> use)
    {
        await using var services = site.Services.CreateAsyncScope();
        return await use(services.ServiceProvider.GetRequiredService<IMemberManager>());
    }

    private Task<string> GetTokenAsync(string email) =>
        UseMembersAsync(async members => await members.GeneratePasswordResetTokenAsync((await members.FindByEmailAsync(email))!));

    /// <summary>Everything Umbraco stores about a member, except when it was saved and when its password changed.</summary>
    private Dictionary<string, string?> ReadMember(Guid key)
    {
        using var services = site.Services.CreateScope();
        var members = services.ServiceProvider.GetRequiredService<IMemberService>();
        var member = members.GetById(key)!;
        var values = typeof(IMember).GetInterfaces().Append(typeof(IMember))
            .SelectMany(t => t.GetProperties())
            .Where(p => p.GetIndexParameters().Length == 0 &&
                        p.Name is not (nameof(IMember.UpdateDate) or nameof(IMember.VersionId) or nameof(IMember.LastPasswordChangeDate)) &&
                        (p.PropertyType.IsValueType || p.PropertyType == typeof(string)))
            .DistinctBy(p => p.Name)
            .ToDictionary(p => p.Name, p => p.GetValue(member)?.ToString());
        values["Roles"] = string.Join(',', members.GetAllRoles(member.Id));
        foreach (var property in member.Properties)
        {
            values[$"Property {property.Alias}"] = property.GetValue()?.ToString();
        }

        return values;
    }

    private async Task SendCardAsync(string email, Guid? issuedToCustomerId = null)
    {
        using var admin = await site.CreateAdministratorClientAsync();
        using var issued = await admin.PostAsJsonAsync(
            "/umbraco/api/v1/gift-cards",
            new { initialBalance = 50, currencyCode = "GBP", recipientEmail = email, issuedToCustomerId });
        issued.StatusCode.ShouldBe(HttpStatusCode.Created, await issued.Content.ReadAsStringAsync());
    }

    private async Task<bool> ResetPasswordAsync(string email, string token)
    {
        using var client = site.CreateStorefrontClient();
        using var response = await client.PostAsJsonAsync("/api/merchello/checkout/reset-password", new { email, token, newPassword = NewPassword });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("success").GetBoolean();
    }

    private async Task<HttpClient> SignInAsync(string email, string password)
    {
        var client = site.CreateStorefrontClient();
        (await SignInAsync(client, email, password)).ShouldBeTrue();
        return client;
    }

    private async Task<bool> TrySignInAsync(string email, string password)
    {
        using var client = site.CreateStorefrontClient();
        return await SignInAsync(client, email, password);
    }

    private static async Task<bool> SignInAsync(HttpClient client, string email, string password)
    {
        using var response = await client.PostAsJsonAsync("/api/merchello/checkout/sign-in", new { email, password });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("success").GetBoolean();
    }

    private static async Task<int> CountCardsAsync(HttpClient shopper) =>
        (await shopper.GetFromJsonAsync<JsonElement>("/api/merchello/account/gift-cards")).GetArrayLength();
}
