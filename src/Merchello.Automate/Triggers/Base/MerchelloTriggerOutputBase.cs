namespace Merchello.Automate.Triggers.Base;

/// <summary>
/// Base output payload for Merchello Automate triggers, carrying optional multi-store identity
/// so optional store filtering and Workspace Service Account store RBAC apply uniformly across all triggers.
/// </summary>
public abstract class MerchelloTriggerOutputBase
{
    public Guid? StoreId { get; set; }

    public string? StoreKey { get; set; }
}
