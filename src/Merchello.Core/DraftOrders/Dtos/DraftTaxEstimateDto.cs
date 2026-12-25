namespace Merchello.Core.DraftOrders.Dtos;

/// <summary>
/// The tax of a draft order that was saved while the tax provider of the store gave no answer.
/// </summary>
public class DraftTaxEstimateDto
{
    /// <summary>What staff must know, in English.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// The tax rates of the store that were used, such as "Machine 20%, delivery 20%". Null when the store has no rate either,
    /// so the draft order has no tax and cannot be sent or converted yet.
    /// </summary>
    public string? Rates { get; set; }
}
