using Merchello.Core.BackInStock.Models;

namespace Merchello.Core.BackInStock.Dtos;

public class BackInStockSubscriptionDto
{
    public Guid Id { get; set; }
    public Guid ProductRootId { get; set; }
    public Guid ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string? VariantName { get; set; }
    public string? Sku { get; set; }
    public string Email { get; set; } = string.Empty;
    public Guid? CustomerId { get; set; }
    public string? Culture { get; set; }
    public BackInStockSubscriptionStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = "default";
    public DateTime DateCreatedUtc { get; set; }
    public DateTime? NotifiedAtUtc { get; set; }
    public DateTime? UnsubscribedAtUtc { get; set; }
    public DateTime? ExpiredAtUtc { get; set; }
    public int NotificationAttempts { get; set; }
    public string? LastError { get; set; }
}
