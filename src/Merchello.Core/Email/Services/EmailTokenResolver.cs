using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Resolves token expressions to actual values using reflection.
/// Tokens use the format {{path.to.property}}.
/// </summary>
public partial class EmailTokenResolver(IEmailTopicRegistry topicRegistry) : IEmailTokenResolver
{
    // Matches {{tokenPath}} or {{tokenPath | default fallback}} patterns
    [GeneratedRegex(@"\{\{([a-zA-Z0-9_.]+)(?:\s*\|\s*([^}]+))?\}\}")]
    private static partial Regex TokenPattern();

    // Thread-safe cache of available tokens by notification type
    private readonly ConcurrentDictionary<Type, IReadOnlyList<TokenInfo>> _tokenCache = new();

    public string ResolveTokens<TNotification>(string template, EmailModel<TNotification> model)
        where TNotification : MerchelloNotification
    {
        if (string.IsNullOrEmpty(template))
            return template;

        return TokenPattern().Replace(template, match =>
        {
            var path = match.Groups[1].Value;
            var fallbackGroup = match.Groups[2];
            var value = ResolveToken(path, model);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }

            if (fallbackGroup.Success)
            {
                return fallbackGroup.Value.Trim();
            }

            return value ?? match.Value; // Keep original if not resolved
        });
    }

    public bool HasUnresolvedTokens(string? input) =>
        !string.IsNullOrEmpty(input) && TokenPattern().IsMatch(input);

    public string? ResolveToken<TNotification>(string path, EmailModel<TNotification> model)
        where TNotification : MerchelloNotification
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var parts = path.Split('.');
        if (parts.Length == 0)
            return null;

        // Support top-level {{orderStatusUrl}} or {{notification.orderStatusUrl}} for persistent signed order status links
        if ((parts.Length == 1 && string.Equals(parts[0], "orderStatusUrl", StringComparison.OrdinalIgnoreCase)) ||
            (parts.Length == 2 &&
             string.Equals(parts[0], "notification", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(parts[1], "orderStatusUrl", StringComparison.OrdinalIgnoreCase)))
        {
            if (!string.IsNullOrWhiteSpace(model.OrderStatusUrl))
            {
                return model.OrderStatusUrl;
            }

            return !string.IsNullOrWhiteSpace(model.Store.WebsiteUrl)
                ? StoreUrlHelper.BuildStorefrontUrl(model.Store.WebsiteUrl, "/checkout/order-lookup")
                : "/checkout/order-lookup";
        }

        object? current = parts[0].ToLowerInvariant() switch
        {
            "store" => model.Store,
            "config" or "configuration" => model.Configuration,
            "notification" => model.Notification,
            // Direct access to notification properties (e.g., order.customerEmail instead of notification.order.customerEmail)
            _ => GetPropertyValue(model.Notification, parts[0]) ?? GetPropertyValue(model.Store, parts[0])
        };

        if (current == null)
            return null;

        // Navigate remaining path
        var startIndex = parts[0].ToLowerInvariant() switch
        {
            "store" or "config" or "configuration" or "notification" => 1,
            _ => 1 // Already resolved first part from notification/store
        };

        for (var i = startIndex; i < parts.Length; i++)
        {
            current = GetPropertyValue(current, parts[i]);
            if (current == null)
                return null;
        }

        return FormatValue(current);
    }

    public IReadOnlyList<TokenInfo> GetAvailableTokens(string topic)
    {
        var notificationType = topicRegistry.GetNotificationType(topic);
        if (notificationType == null)
            return [];

        return GetTokensForType(notificationType);
    }

    public IReadOnlyList<TokenInfo> GetAvailableTokens<TNotification>()
        where TNotification : MerchelloNotification
    {
        return GetTokensForType(typeof(TNotification));
    }

    private IReadOnlyList<TokenInfo> GetTokensForType(Type notificationType)
    {
        return _tokenCache.GetOrAdd(notificationType, type =>
        {
            var tokens = new List<TokenInfo>();

            // Add store context tokens
            tokens.AddRange(GetTokensFromType(typeof(EmailStoreContext), "store", 0, []));

            // Add notification tokens
            tokens.AddRange(GetTokensFromType(type, "", 0, []));

            // Advertise persistent signed orderStatusUrl for order/invoice/payment/shipment topics
            if (SupportsOrderStatusUrlToken(type))
            {
                tokens.Add(new TokenInfo
                {
                    Path = "orderStatusUrl",
                    DisplayName = "Order Status URL",
                    Description = "Persistent signed link where customers can track order status and shipments without logging in.",
                    DataType = "string"
                });
            }

            return tokens.AsReadOnly();
        });
    }

    private static bool SupportsOrderStatusUrlToken(Type notificationType) =>
        notificationType == typeof(InvoiceSavedNotification) ||
        notificationType == typeof(InvoiceCancelledNotification) ||
        notificationType == typeof(InvoiceReminderNotification) ||
        notificationType == typeof(InvoiceOverdueNotification) ||
        notificationType == typeof(OrderCreatedNotification) ||
        notificationType == typeof(OrderStatusChangedNotification) ||
        notificationType == typeof(OrderCustomStatusChangedNotification) ||
        notificationType == typeof(PaymentCreatedNotification) ||
        notificationType == typeof(PaymentCapturedNotification) ||
        notificationType == typeof(PaymentRefundedNotification) ||
        notificationType == typeof(ShipmentCreatedNotification) ||
        notificationType == typeof(ShipmentStatusChangedNotification) ||
        notificationType == typeof(ShipmentSavedNotification);

    private static List<TokenInfo> GetTokensFromType(Type type, string prefix, int depth, HashSet<Type> visitedTypes)
    {
        // Allow depth up to 4 so deep domain paths like shipment.order.invoice.billingAddress.email are discovered,
        // while tracking visited ancestor types on the current branch to prevent circular navigation loops.
        if (depth > 4 || !visitedTypes.Add(type))
            return [];

        var tokens = new List<TokenInfo>();

        try
        {
            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                    continue;

                var path = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                var displayName = SplitCamelCase(prop.Name);

                // Simple types
                if (IsSimpleType(prop.PropertyType))
                {
                    tokens.Add(new TokenInfo
                    {
                        Path = ToCamelCase(path),
                        DisplayName = displayName,
                        DataType = GetDataTypeName(prop.PropertyType)
                    });
                }
                // Complex types - recurse
                else if (!prop.PropertyType.IsGenericType &&
                         !prop.PropertyType.IsArray &&
                         prop.PropertyType.IsClass &&
                         prop.PropertyType != typeof(string))
                {
                    tokens.AddRange(GetTokensFromType(prop.PropertyType, path, depth + 1, visitedTypes));
                }
            }
        }
        finally
        {
            visitedTypes.Remove(type);
        }

        return tokens;
    }

    private static object? GetPropertyValue(object? obj, string propertyName)
    {
        if (obj == null || string.IsNullOrWhiteSpace(propertyName))
            return null;

        var type = obj.GetType();
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        // Skip indexed properties (e.g., Item[int]) to prevent TargetParameterCountException / AmbiguousMatchException
        var property = properties.FirstOrDefault(p =>
            p.CanRead &&
            p.GetIndexParameters().Length == 0 &&
            string.Equals(p.Name, propertyName, StringComparison.OrdinalIgnoreCase));

        return property?.GetValue(obj);
    }

    private static string FormatValue(object value)
    {
        return value switch
        {
            null => "",
            DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            decimal d => d.ToString("0.00", CultureInfo.InvariantCulture),
            double dbl => dbl.ToString("0.00", CultureInfo.InvariantCulture),
            float flt => flt.ToString("0.00", CultureInfo.InvariantCulture),
            bool b => b ? "Yes" : "No",
            OrderStatus status => status.ToLabel(),
            ShipmentStatus status => status.ToLabel(),
            ReturnStatus status => status.GetStatusLabel(),
            SubscriptionStatus status => status.GetStatusLabel(),
            Enum other => SplitCamelCase(other.ToString()),
            _ => value.ToString() ?? ""
        };
    }

    private static bool IsSimpleType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        return underlying.IsPrimitive ||
               underlying.IsEnum ||
               underlying == typeof(string) ||
               underlying == typeof(decimal) ||
               underlying == typeof(DateTime) ||
               underlying == typeof(DateTimeOffset) ||
               underlying == typeof(Guid);
    }

    private static string GetDataTypeName(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (underlying == typeof(string)) return "string";
        if (underlying == typeof(int) || underlying == typeof(long)) return "integer";
        if (underlying == typeof(decimal) || underlying == typeof(double) || underlying == typeof(float)) return "decimal";
        if (underlying == typeof(bool)) return "boolean";
        if (underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset)) return "datetime";
        if (underlying == typeof(Guid)) return "guid";

        return underlying.Name.ToLowerInvariant();
    }

    private static string SplitCamelCase(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var result = System.Text.RegularExpressions.Regex.Replace(input, "([A-Z])", " $1").Trim();
        return char.ToUpperInvariant(result[0]) + result[1..];
    }

    private static string ToCamelCase(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var parts = input.Split('.');
        return string.Join(".", parts.Select(p =>
            p.Length > 0 ? char.ToLowerInvariant(p[0]) + p[1..] : p));
    }
}
