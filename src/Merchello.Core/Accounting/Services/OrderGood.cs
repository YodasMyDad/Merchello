namespace Merchello.Core.Accounting.Services;

/// <summary>
/// What happened to one product that an order line needs. A bundle that is sent as its parts has one of these per part.
/// </summary>
/// <param name="PerUnit">How many of the product one unit of the line needs.</param>
/// <param name="Taken">How many have left stock, by parcel or by a "shipped" status without parcels.</param>
/// <param name="Reserved">How many are reserved for the order now.</param>
internal sealed record OrderGood(Guid LineId, Guid ProductId, int PerUnit, int Ordered, int Taken, int Reserved)
{
    /// <summary>
    /// How many still have to leave stock. Those that are not reserved must come from what nobody else has reserved.
    /// </summary>
    public int Open => Math.Max(0, Ordered - Taken);
}
