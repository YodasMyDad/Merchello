namespace Merchello.Core.Shipping.Models;

/// <summary>
/// Distinguishes standard parcel carrier shipping from Click &amp; Collect local pickup.
/// </summary>
public enum ShipmentType
{
    /// <summary>
    /// Standard parcel delivery shipped to the customer's address.
    /// </summary>
    Parcel = 0,

    /// <summary>
    /// Click &amp; Collect local pickup at a store/warehouse location.
    /// </summary>
    LocalPickup = 10
}
