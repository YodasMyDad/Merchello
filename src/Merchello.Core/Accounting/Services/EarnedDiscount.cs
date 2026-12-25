namespace Merchello.Core.Accounting.Services;

/// <summary>
/// What a promotion is worth, in the invoice currency: for the whole order, or per line in that line's own tax terms.
/// </summary>
internal sealed record EarnedDiscount(decimal WholeOrder, Dictionary<Guid, decimal> Lines)
{
    /// <summary>The promotion earns nothing.</summary>
    public static EarnedDiscount None => new(0m, []);
}
