namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// What a store still has to finish. Shown before the store is archived.
/// </summary>
public class StoreOpenBusinessDto
{
    /// <summary>Orders that are not fully shipped and not cancelled.</summary>
    public int OpenOrderCount { get; set; }

    /// <summary>Subscriptions that can still renew, paused and unpaid ones included.</summary>
    public int ActiveSubscriptionCount { get; set; }
}
