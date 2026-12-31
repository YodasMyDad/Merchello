using System.Collections;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Renders every email template that Merchello ships, as the site does, and reads the text that the customer sees.
/// </summary>
[Collection(HttpTestCollection.Name)]
public partial class ShippedEmailTemplateHttpTests(MerchelloHttpFixture site)
{
    private const string TemplateFolder = "src/Merchello/App_Plugins/Merchello/Views/Emails";

    /// <summary>How much of the optional data is there.</summary>
    public enum Data
    {
        Full,

        /// <summary>The store has a name only.</summary>
        StoreNameOnly,

        /// <summary>As <see cref="StoreNameOnly"/>, and every optional text of the order, customer and so on is empty.</summary>
        RequiredOnly,

        /// <summary>As <see cref="Full"/>, for an order that the customer collects.</summary>
        FullPickup,

        /// <summary>As <see cref="RequiredOnly"/>, for an order that the customer collects.</summary>
        RequiredOnlyPickup
    }

    public static TheoryData<string, Data> Templates()
    {
        var data = new TheoryData<string, Data>();
        foreach (var path in Directory.GetFiles(Path.Combine(RepositoryRoot.Path, TemplateFolder), "*.cshtml").Order(StringComparer.Ordinal))
        {
            if (!Path.GetFileName(path).StartsWith('_'))
            {
                foreach (var amount in Enum.GetValues<Data>())
                {
                    data.Add(Path.GetFileName(path), amount);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task Template_ShowsOnlyFinishedText(string template, Data amount)
    {
        await using var scope = site.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var presets = services.GetRequiredService<IEmailStarterPresetsService>().GetStarterPresets().Where(p => p.TemplatePath == template).ToList();
        presets.ShouldNotBeEmpty("Every shipped template belongs to a starter email");

        foreach (var preset in presets)
        {
            var notification = services.GetRequiredService<ISampleNotificationFactory>().CreateSampleNotification(preset.Topic).ShouldNotBeNull();
            var isFull = amount is Data.Full or Data.FullPickup;
            if (isFull)
            {
                notification.State[Core.Constants.NotificationStateKeys.OrderStatusUrl] = "https://shop.example.com/order/1";
            }

            ChangeAll(notification, amount, []);

            var model = CreateModel(notification, isFull ? FullStore() : new EmailStoreContext { Name = "Test Shop" }, preset.Topic);

            var html = await services.GetRequiredService<IEmailTemplateRenderer>().RenderAsync(template, model);
            var subject = (string)typeof(IEmailTokenResolver).GetMethod(nameof(IEmailTokenResolver.ResolveTokens))!
                .MakeGenericMethod(notification.GetType())
                .Invoke(services.GetRequiredService<IEmailTokenResolver>(), [preset.SubjectExpression, model])!;

            var text = VisibleText(html);
            text.ShouldContain("Test Shop");
            Faults(text).ShouldBeEmpty(text);
            // The recipient and the subject need the same data, so an order without a number does not get this far
            if (amount is not (Data.RequiredOnly or Data.RequiredOnlyPickup))
            {
                Faults(subject).ShouldBeEmpty(subject);
            }
        }
    }

    /// <summary>The address is that of the shop, so the name of the shopper has no place there.</summary>
    [Theory]
    [InlineData("OrderConfirmation.cshtml", Core.Constants.EmailTopics.InvoiceCreated)]
    [InlineData("ShipmentPickedUp.cshtml", Core.Constants.EmailTopics.ShipmentPickedUp)]
    public async Task PickupLocation_DoesNotNameTheShopper(string template, string topic)
    {
        await using var scope = site.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var notification = services.GetRequiredService<ISampleNotificationFactory>().CreateSampleNotification(topic).ShouldNotBeNull();
        ChangeAll(notification, Data.FullPickup, []);
        var shipment = (notification as ShipmentStatusChangedNotification)?.Shipment;
        var shopper = (shipment?.Address ?? ((InvoiceSavedNotification)notification).Invoice.ShippingAddress).Name.ShouldNotBeNull();
        if (shipment != null)
        {
            shipment.ShipmentType = ShipmentType.LocalPickup;
        }

        var html = await services.GetRequiredService<IEmailTemplateRenderer>().RenderAsync(template, CreateModel(notification, FullStore(), topic));
        var ownCopy = services.GetRequiredService<ICustomEmailCopyRenderer>().Render(
            new EmailConfiguration { Name = topic, Topic = topic, UseCustomCopy = true, BodyContent = "<p>Hello</p>", IncludeOrderSummary = true },
            CreateModel(notification, FullStore(), topic),
            notification.GetType(),
            FullStore(),
            new EmailThemeSettings()).Html;

        topic.ShouldSatisfyAllConditions(() => AssertPickupAddress(html), () => AssertPickupAddress(ownCopy));

        void AssertPickupAddress(string source)
        {
            var lines = VisibleText(source).Split('\n');
            var heading = Array.FindIndex(lines, line => line.StartsWith("Pickup ", StringComparison.Ordinal) && line.Length < 20);
            heading.ShouldBeGreaterThanOrEqualTo(0, VisibleText(source));
            lines.Skip(heading + 1).Take(2).ShouldNotContain(shopper);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LowStock_NamesTheWarehouse(bool stillExists)
    {
        var name = $"Warehouse {Guid.NewGuid():N}";
        var id = Guid.NewGuid();
        if (stillExists)
        {
            await site.SeedAsync(data => id = data.CreateWarehouse(name, "GB").Id);
        }

        await using var scope = site.Services.CreateAsyncScope();
        var html = await scope.ServiceProvider.GetRequiredService<IEmailTemplateRenderer>().RenderAsync(
            "LowStockAlert.cshtml",
            CreateModel(new LowStockNotification(Guid.NewGuid(), id, "Jacket", 3, 5), FullStore(), Core.Constants.EmailTopics.InventoryLowStock));

        var text = VisibleText(html);
        text.ShouldNotContain(id.ToString());
        text.Contains(name).ShouldBe(stillExists, text);
        text.Contains("Warehouse").ShouldBe(stillExists, text);
    }

    [Theory]
    [InlineData("contact us@if (!string.IsNullOrEmpty(x)) { at a@b.com }.", "@if")]
    [InlineData("Hi @Model.Name", "@Model.Name")]
    [InlineData("Order {{invoice.number}}", "{")]
    [InlineData("contact us .", " .")]
    [InlineData("packed at .", " .")]
    [InlineData("Item ()", "()")]
    [InlineData("Order # is ready", "# ")]
    public void AFaultInTheText_IsFound(string text, string fault) => Faults(text).ShouldContain(fault);

    [Fact]
    public void AnAddress_IsNoFault() => Faults("Write to shop@example.com, or call us (free). Order #12!").ShouldBeEmpty();

    /// <summary>Code that Razor printed, tokens that nobody replaced, and the holes that a missing value leaves in a sentence.</summary>
    private static List<string> Faults(string text) =>
        FaultPattern().Matches(EmailAddress().Replace(text, "address")).Select(m => m.Value).ToList();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[a-z]{2,}\b(?!\()")]
    private static partial Regex EmailAddress();

    [GeneratedRegex(@"@[\w.]*|[{}]| [.,;:!?](?!\w)|\(\s*\)|# |#$|\$""")]
    private static partial Regex FaultPattern();

    private static string VisibleText(string html)
    {
        var body = Regex.Replace(html, @"<!--.*?-->|<style.*?</style>|<head.*?</head>", " ", RegexOptions.Singleline);
        body = Regex.Replace(body, @"</?(td|th|tr|table|div|p|br|h\d|li|ul)\b[^>]*>", "\n");
        body = WebUtility.HtmlDecode(Regex.Replace(body, "<[^>]+>", string.Empty));
        return string.Join('\n', body.Split('\n').Select(line => Regex.Replace(line, @"\s+", " ").Trim()).Where(line => line.Length > 0));
    }

    private static object CreateModel(MerchelloNotification notification, EmailStoreContext store, string topic)
    {
        var type = typeof(EmailModel<>).MakeGenericType(notification.GetType());
        var model = Activator.CreateInstance(type)!;
        type.GetProperty(nameof(EmailModel.Notification))!.SetValue(model, notification);
        type.GetProperty(nameof(EmailModel.Store))!.SetValue(model, store);
        type.GetProperty(nameof(EmailModel.Configuration))!.SetValue(model, new EmailConfiguration { Name = topic, Topic = topic });
        return model;
    }

    private static EmailStoreContext FullStore() => new()
    {
        Name = "Test Shop",
        Email = "shop@example.com",
        Phone = "020 7946 0000",
        WebsiteUrl = "https://shop.example.com",
        Address = new Address { AddressOne = "1 High Street, London" },
        ReturnAddress = "1 High Street, London",
        CurrencyCode = "GBP",
        CurrencySymbol = "£",
        FooterText = "Thank you for your order.",
        SocialLinks = [new EmailSocialLink { Platform = "instagram", Url = "https://instagram.com/testshop" }]
    };

    /// <summary>
    /// Sets the delivery type of every order in the notification and in all that it refers to, and with
    /// <see cref="Data.RequiredOnly"/> every text that may be null to null.
    /// </summary>
    private static void ChangeAll(object item, Data amount, HashSet<object> done)
    {
        if (!done.Add(item))
        {
            return;
        }

        if (item is IEnumerable list)
        {
            foreach (var entry in list.Cast<object?>().Where(IsMerchelloObject))
            {
                ChangeAll(entry!, amount, done);
            }

            return;
        }

        if (item is Order order && amount is (Data.FullPickup or Data.RequiredOnlyPickup))
        {
            order.FulfillmentType = ShipmentType.LocalPickup;
        }

        var nullability = new NullabilityInfoContext();
        for (var type = item.GetType(); type != null && type != typeof(object); type = type.BaseType)
        {
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.FieldType == typeof(string))
                {
                    if (amount is (Data.RequiredOnly or Data.RequiredOnlyPickup) && nullability.Create(field).ReadState == NullabilityState.Nullable)
                    {
                        field.SetValue(item, null);
                    }
                }
                else if (field.GetValue(item) is { } value && (IsMerchelloObject(value) || value is IEnumerable))
                {
                    ChangeAll(value, amount, done);
                }
            }
        }
    }

    private static bool IsMerchelloObject(object? value) =>
        value != null && value.GetType() is { IsClass: true } type && type.Namespace?.StartsWith("Merchello.", StringComparison.Ordinal) == true;
}
