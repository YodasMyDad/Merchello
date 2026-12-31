using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Email.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Email;

/// <summary>
/// Every value an email topic can print is either known to be harmless or known to be a secret.
/// A topic that can print a secret must have its stored body protected.
/// </summary>
public class EmailTopicSecretsTests
{
    private static readonly Regex MayBeSecret = new(
        "(code|pin|card|number|token|secret|password|link|url|uri|key|hash|stamp|data|json|signature)s?$",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// Reviewed: nobody can spend, sign in, download or pay with these. A new name must be added here or to
    /// <see cref="EmailSecretTokens"/> after someone has decided which of the two it is.
    /// </summary>
    private static readonly HashSet<string> Harmless = new(StringComparer.Ordinal)
    {
        // Public pages, pictures and tracking pages
        "ImageUrl", "ProductUrl", "Url", "CanonicalUrl", "RootUrl", "TrackingUrl", "LogoUrl", "WebsiteUrl", "ProfileUri",
        // The order status page shows the order; it cannot be used to pay, download or sign in
        "OrderStatusUrl",
        // Identifiers and reference data
        "CurrencyCode", "StoreCurrencyCode", "SettlementCurrencyCode", "CountryCode", "RegionCode", "CountyStateCode",
        "StateOrProvinceCode", "PostalCode", "HsCode", "MerchantCode", "ShippingServiceCode", "Barcode", "ErrorCode",
        "Supplier.Code", "Warehouse.Code", "CountyState.Code",
        "MemberKey", "ProviderKey", "FulfilmentProviderKey", "ShippingProviderKey", "IdempotencyKey", "VariantOptionsKey",
        "ImageMediaKey", "MediaKey", "ConcurrencyStamp", "ProductRootLinks",
        // The names of the settings that a store takes from the global configuration, never their values
        "GlobalConfigurationKeys",
        "InvoiceNumber", "OrderNumber", "DraftNumber", "RmaNumber", "TrackingNumber", "BatchNumber", "ReminderNumber",
        "EmailSequenceNumber", "TaxExemptionNumber", "AttemptNumber", "InstallmentNumber", "PurchaseOrderNumber",
        // The whole gift card: its own properties are looked at one by one
        "GiftCard",
        // Bags of data and settings that no token can reach
        "ExtendedData", "ProtectedExtendedDataJson", "CustomPropertiesJson", "ElementPropertyData", "ProviderData", "TagsJson",
        "ProductItemsJson", "ExcludedRegionsJson", "PostcodeRulesJson", "ShippingCostsJson", "ShippingPriceTiersJson",
        "ShippingQuantityTiersJson", "ShippingWeightTiersJson", "PickupOperatingHoursJson", "ProviderConfigsJson",
        "ServiceRegionsJson", "Metadata", "ExcludedServiceTypesJson", "ServiceMarkupsJson"
    };

    /// <summary>
    /// Secrets that hang off every order through its payments, warehouses and shipping. No shipped template prints them,
    /// so the topic stays readable for staff. A subject line that uses one is still hidden.
    /// </summary>
    private static readonly HashSet<string> SecretsOutsideTheMessage = new(StringComparer.Ordinal)
    {
        "PaymentActionRequired.ClientSecret", "PaymentActionRequired.RedirectUrl",
        "PaymentActionRequired.ChallengeUrl", "PaymentActionRequired.ChallengeData",
        "ProviderConfiguration.SettingsJson"
    };

    [Fact]
    public void EveryTopicThatCanPrintASecret_IsMarkedSensitive()
    {
        List<string> undecided = [];
        List<string> unprotected = [];

        foreach (var topic in new EmailTopicRegistry().GetAllTopics())
        {
            foreach (var property in GetReachableProperties(topic.NotificationType))
            {
                var owner = property.DeclaringType!.Name;
                var name = $"{owner}.{property.Name}";
                if (Harmless.Contains(property.Name) || Harmless.Contains(name))
                {
                    continue;
                }

                var isSecret = EmailSecretTokens.IsSecret($"{JsonNamingPolicy.CamelCase.ConvertName(owner)}.{JsonNamingPolicy.CamelCase.ConvertName(property.Name)}");
                if (!isSecret)
                {
                    undecided.Add(name);
                }
                else if (!SecretsOutsideTheMessage.Contains(name) && !EmailService.IsSensitiveBodyTopic(topic.Topic))
                {
                    unprotected.Add($"{topic.Topic}: {name}");
                }
            }
        }

        undecided.Distinct().Order().ShouldBeEmpty("Decide whether these can be used to get access or money.");
        unprotected.Distinct().Order().ShouldBeEmpty("Add these topics to EmailService.SensitiveBodyTopics.");
    }

    [Theory]
    [InlineData("giftCard.code", true)]
    [InlineData("notification.giftCard.code", true)]
    [InlineData("giftCard.pin", true)]
    [InlineData("resetUrl", true)]
    [InlineData("recoveryLink", true)]
    [InlineData("supplier.code", false)]
    [InlineData("giftCard.currencyCode", false)]
    [InlineData("order.invoiceNumber", false)]
    public void IsSecret_KnowsWhichTokensGiveAccessOrMoney(string token, bool expected) =>
        EmailSecretTokens.IsSecret(token).ShouldBe(expected);

    private static IEnumerable<PropertyInfo> GetReachableProperties(Type notificationType)
    {
        HashSet<Type> seen = [];
        Queue<Type> pending = new([notificationType]);
        while (pending.TryDequeue(out var type))
        {
            foreach (var argument in type.IsGenericType ? type.GetGenericArguments() : [])
            {
                pending.Enqueue(argument);
            }

            if (type.IsArray)
            {
                pending.Enqueue(type.GetElementType()!);
            }

            if (type.IsEnum || type.Namespace?.StartsWith("Merchello", StringComparison.Ordinal) != true || !seen.Add(type))
            {
                continue;
            }

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                pending.Enqueue(property.PropertyType);
                if (MayBeSecret.IsMatch(property.Name) && property.PropertyType != typeof(bool) && property.PropertyType != typeof(bool?))
                {
                    yield return property;
                }
            }
        }
    }
}
