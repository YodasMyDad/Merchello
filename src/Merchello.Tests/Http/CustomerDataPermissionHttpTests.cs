using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.Data;
using Merchello.Core.Email.Models;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// E-mail and webhook logs, the waiting list, gift cards and reviews open with a permission of their own.
/// What they hold about customers needs <c>Merchello.Customers.Read</c> as well.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class CustomerDataPermissionHttpTests(MerchelloHttpFixture site)
{
    private const string Api = "/umbraco/api/v1";
    private const string Name = "Wilhelmina Okonkwo";
    private const string Street = "7 Quarry Bank";

    private readonly string _email = $"wilhelmina-{Guid.NewGuid():N}@example.com";

    [Fact]
    public async Task EmailLog_ShowsCustomerData_OnlyWithTheCustomerPermission()
    {
        var (configurationId, deliveryId) = await AddEmailDeliveryAsync();
        string[] paths = [$"{Api}/emails/{configurationId}/deliveries", $"{Api}/emails/deliveries/{deliveryId}"];

        foreach (var path in paths)
        {
            var hidden = await ReadAsync(path, MerchelloPermissions.Settings.Read);
            ShouldHideTheCustomer(hidden);
            hidden.ShouldContain("Mailbox full");
            hidden.ShouldContain("shop@example.com");

            (await ReadAsync(path, MerchelloPermissions.Settings.Read, MerchelloPermissions.Customers.Read)).ShouldContain(_email);
        }

        var detail = JsonDocument.Parse(await ReadAsync(paths[1], MerchelloPermissions.Settings.Read)).RootElement;
        detail.GetProperty("isBodyRedacted").GetBoolean().ShouldBeTrue();
        detail.GetProperty("isCustomerDataHidden").GetBoolean().ShouldBeTrue();
        detail.GetProperty("statusDisplay").GetString().ShouldBe("Failed");

        detail = JsonDocument.Parse(await ReadAsync(
            paths[1], MerchelloPermissions.Settings.Read, MerchelloPermissions.Customers.Read)).RootElement;
        detail.GetProperty("isBodyRedacted").GetBoolean().ShouldBeFalse();
        detail.GetProperty("isCustomerDataHidden").GetBoolean().ShouldBeFalse();
        detail.GetProperty("emailBody").GetString()!.ShouldContain(Street);
    }

    [Fact]
    public async Task RetryingAnEmail_ShowsTheRecipient_OnlyWithTheCustomerPermission()
    {
        var (_, deliveryId) = await AddEmailDeliveryAsync();
        using var staff = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Settings.Read, MerchelloPermissions.Settings.Write);

        using var retried = await staff.PostAsync($"{Api}/emails/deliveries/{deliveryId}/retry", null);

        var body = await retried.Content.ReadAsStringAsync();
        retried.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        ShouldHideTheCustomer(body);
    }

    [Fact]
    public async Task WebhookLog_ShowsCustomerData_OnlyWithTheCustomerPermission()
    {
        var delivery = new OutboundDelivery
        {
            DeliveryType = OutboundDeliveryType.Webhook,
            Topic = "order.created",
            TargetUrl = "https://erp.example.com/hook",
            RequestBody = $$"""{ "billingAddress": { "name": "{{Name}}", "addressOne": "{{Street}}", "email": "{{_email}}" } }""",
            ResponseBody = $$"""{ "received": { "name": "{{Name}}", "addressOne": "{{Street}}" } }""",
            ResponseStatusCode = 500,
            ErrorMessage = "HTTP 500",
            Status = OutboundDeliveryStatus.Failed
        };
        var subscription = new WebhookSubscription
        {
            Name = "ERP", Topic = "order.created", TargetUrl = "https://erp.example.com/hook", IsActive = false
        };
        delivery.ConfigurationId = subscription.Id;
        await SaveAsync(subscription, delivery);

        var path = $"{Api}/webhooks/deliveries/{delivery.Id}";
        var hidden = await ReadAsync(path, MerchelloPermissions.Settings.Read);
        ShouldHideTheCustomer(hidden);
        hidden.ShouldContain("HTTP 500");
        hidden.ShouldContain("https://erp.example.com/hook");
        JsonDocument.Parse(hidden).RootElement.GetProperty("isCustomerDataHidden").GetBoolean().ShouldBeTrue();

        var shown = await ReadAsync(path, MerchelloPermissions.Settings.Read, MerchelloPermissions.Customers.Read);
        shown.ShouldContain(_email);
        shown.ShouldContain(Street);
        JsonDocument.Parse(shown).RootElement.GetProperty("isCustomerDataHidden").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task WaitingList_ShowsAndFindsAddresses_OnlyWithTheCustomerPermission()
    {
        var subscriptionId = Guid.Empty;
        await site.SeedAsync(data =>
        {
            var product = data.CreateProduct($"Kettle {Guid.NewGuid():N}");
            var waiting = new BackInStockSubscription
            {
                ProductId = product.Id,
                ProductRootId = product.ProductRootId,
                Email = _email,
                NormalizedEmail = _email,
                UnsubscribeNonce = Guid.NewGuid().ToString("N"),
                LastError = $"No mailbox {_email}"
            };
            data.Add(waiting);
            subscriptionId = waiting.Id;
        });

        var list = await ReadAsync($"{Api}/back-in-stock?pageSize=200", MerchelloPermissions.Catalog.Read);
        list.ShouldContain(subscriptionId.ToString());
        ShouldHideTheCustomer(list);

        // Finding nothing for an address and something for another one would tell who is waiting.
        var search = $"{Api}/back-in-stock?search={Uri.EscapeDataString(_email)}";
        (await ReadAsync(search, MerchelloPermissions.Catalog.Read)).ShouldNotContain(subscriptionId.ToString());

        var found = await ReadAsync(search, MerchelloPermissions.Catalog.Read, MerchelloPermissions.Customers.Read);
        found.ShouldContain(subscriptionId.ToString());
        found.ShouldContain(_email);
    }

    [Fact]
    public async Task GiftCards_ShowAndFindTheRecipient_OnlyWithTheCustomerPermission()
    {
        using var admin = await site.CreateAdministratorClientAsync();
        using var issued = await admin.PostAsJsonAsync($"{Api}/gift-cards", new
        {
            initialBalance = 50, currencyCode = "GBP", recipientEmail = _email, recipientName = Name, personalMessage = $"See you at {Street}"
        });
        var card = JsonDocument.Parse(await issued.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;

        foreach (var path in new[] { $"{Api}/gift-cards?pageSize=200", $"{Api}/gift-cards/{card}" })
        {
            var hidden = await ReadAsync(path, MerchelloPermissions.Discounts.Read);
            hidden.ShouldContain(card);
            ShouldHideTheCustomer(hidden);
            (await ReadAsync(path, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Customers.Read)).ShouldContain(_email);
        }

        foreach (var term in new[] { _email, Name })
        {
            var search = $"{Api}/gift-cards?pageSize=200&search={Uri.EscapeDataString(term)}";
            (await ReadAsync(search, MerchelloPermissions.Discounts.Read)).ShouldNotContain(card);
            (await ReadAsync(search, MerchelloPermissions.Discounts.Read, MerchelloPermissions.Customers.Read)).ShouldContain(card);
        }
    }

    [Fact]
    public async Task Reviews_ShowAndFindTheAddressOfTheAuthor_OnlyWithTheCustomerPermission()
    {
        var review = new ProductReview { AuthorName = "Mina", AuthorEmail = _email, Rating = 5, Body = "Boils fast." };
        await site.SeedAsync(data =>
        {
            review.ProductRootId = data.CreateProduct($"Kettle {Guid.NewGuid():N}").ProductRootId;
            data.Add(review);
        });

        var search = $"{Api}/reviews?search={Uri.EscapeDataString(_email)}";
        foreach (var path in new[] { $"{Api}/reviews?pageSize=200", $"{Api}/reviews/{review.Id}" })
        {
            var hidden = await ReadAsync(path, MerchelloPermissions.Reviews.Read);
            hidden.ShouldContain(review.Id.ToString());
            ShouldHideTheCustomer(hidden);
            (await ReadAsync(path, MerchelloPermissions.Reviews.Read, MerchelloPermissions.Customers.Read)).ShouldContain(_email);
        }

        (await ReadAsync(search, MerchelloPermissions.Reviews.Read)).ShouldNotContain(review.Id.ToString());
        (await ReadAsync(search, MerchelloPermissions.Reviews.Read, MerchelloPermissions.Customers.Read)).ShouldContain(review.Id.ToString());

        using var moderator = await site.CreateBackofficeClientAsync(true, MerchelloPermissions.Reviews.Read, MerchelloPermissions.Reviews.Write);
        foreach (var (path, change) in new (string, object)[] { ("status", new { status = (int)ReviewStatus.Approved }), ("reply", new { reply = "Thank you" }) })
        {
            using var response = await moderator.PutAsJsonAsync($"{Api}/reviews/{review.Id}/{path}", change);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
            ShouldHideTheCustomer(body);
        }
    }

    [Fact]
    public async Task AnApiKey_NeedsTheCustomerPermissionToo()
    {
        var (_, deliveryId) = await AddEmailDeliveryAsync();
        var path = $"{Api}/emails/deliveries/{deliveryId}";
        using var admin = await site.CreateAdministratorClientAsync();
        using var monitoring = await CreateKeyClientAsync(admin, MerchelloPermissions.Settings.Read);
        using var crm = await CreateKeyClientAsync(admin, MerchelloPermissions.Settings.Read, MerchelloPermissions.Customers.Read);

        ShouldHideTheCustomer(await monitoring.GetStringAsync(path));
        (await crm.GetStringAsync(path)).ShouldContain(_email);
    }

    private void ShouldHideTheCustomer(string body)
    {
        body.ShouldNotContain(_email);
        body.ShouldNotContain(Name);
        body.ShouldNotContain(Street);
    }

    private async Task<string> ReadAsync(string path, params string[] permissions)
    {
        using var client = await site.CreateBackofficeClientAsync(true, permissions);
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return body;
    }

    private async Task<(Guid ConfigurationId, Guid DeliveryId)> AddEmailDeliveryAsync()
    {
        var configuration = new EmailConfiguration
        {
            Name = $"Order confirmation {Guid.NewGuid():N}",
            Topic = "order.created",
            TemplatePath = "/Views/Emails/OrderCreated.cshtml",
            ToExpression = "{{order.billingAddress.email}}",
            SubjectExpression = "Your order"
        };
        var delivery = new OutboundDelivery
        {
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = configuration.Id,
            Topic = configuration.Topic,
            EmailRecipients = _email,
            EmailSubject = $"Thank you, {Name}",
            EmailFrom = "shop@example.com",
            EmailBody = $"<p>{Name}</p><p>{Street}</p>",
            ErrorMessage = $"Mailbox full: <{_email}>",
            Status = OutboundDeliveryStatus.Failed,
            ExtendedData = new Dictionary<string, object> { ["cc"] = _email, ["bcc"] = _email, ["replyTo"] = _email }
        };
        await SaveAsync(configuration, delivery);
        return (configuration.Id, delivery.Id);
    }

    private Task SaveAsync(params object[] rows) => site.SeedAsync(data =>
    {
        foreach (var row in rows)
        {
            data.Add(row);
        }
    });

    private async Task<HttpClient> CreateKeyClientAsync(HttpClient admin, params string[] permissions)
    {
        using var created = await admin.PostAsJsonAsync($"{Api}/api-keys", new { name = "Tool", permissions });
        var body = await created.Content.ReadAsStringAsync();
        created.IsSuccessStatusCode.ShouldBeTrue(body);
        var client = site.CreateClient();
        client.DefaultRequestHeaders.Add(
            CommerceApiKeyAuthenticationDefaults.HeaderName,
            JsonDocument.Parse(body).RootElement.GetProperty("plaintextKey").GetString());
        return client;
    }
}
