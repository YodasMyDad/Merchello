using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Factories;

/// <summary>
/// Factory for creating <see cref="CustomOrderStatus"/> entities.
/// </summary>
public class CustomOrderStatusFactory
{
    public CustomOrderStatus Create(
        string alias,
        string name,
        string colorHex,
        OrderStatus mappedOrderStatus,
        int sortOrder = 0,
        bool isActive = true,
        string? triggerEmailTopic = null,
        string? triggerWebhookTopic = null)
    {
        var now = DateTime.UtcNow;
        return new CustomOrderStatus
        {
            Id = GuidExtensions.NewSequentialGuid,
            Alias = alias.Trim().ToLowerInvariant(),
            Name = name.Trim(),
            ColorHex = NormalizeColorHex(colorHex),
            MappedOrderStatus = mappedOrderStatus,
            SortOrder = sortOrder,
            IsActive = isActive,
            TriggerEmailTopic = string.IsNullOrWhiteSpace(triggerEmailTopic) ? null : triggerEmailTopic.Trim(),
            TriggerWebhookTopic = string.IsNullOrWhiteSpace(triggerWebhookTopic) ? null : triggerWebhookTopic.Trim(),
            DateCreated = now,
            DateUpdated = now
        };
    }

    public static string NormalizeColorHex(string? colorHex)
    {
        if (string.IsNullOrWhiteSpace(colorHex))
        {
            return "#3b82f6";
        }

        var trimmed = colorHex.Trim();
        return trimmed.StartsWith('#') ? trimmed : $"#{trimmed}";
    }
}
