namespace Merchello.Core.DraftOrders.Models;

/// <summary>Where the tax rate of a line of a draft order comes from.</summary>
internal enum DraftTaxRateSource
{
    /// <summary>The tax provider of the store worked it out.</summary>
    Provider,

    /// <summary>The tax rates of the store have it for the tax group of the line.</summary>
    TaxGroup,

    /// <summary>Staff typed it, so it wins over the store and its tax provider.</summary>
    Typed
}
