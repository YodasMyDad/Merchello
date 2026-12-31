namespace Merchello.Core.Subscriptions.Dtos;

/// <summary>
/// Why the payment provider did not cancel a subscription. Staff who stopped it there themselves can still cancel it in the
/// shop.
/// </summary>
public class SubscriptionCancelRefusedDto
{
    public string Message { get; set; } = string.Empty;
    public bool CanCancelInShop { get; set; }
}
