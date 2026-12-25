namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// The refunds that a settlement of a return would make now.
/// </summary>
public class ReturnRefundPreviewDto
{
    /// <summary>What the payment gateways refund by themselves.</summary>
    public decimal AutomaticAmount { get; set; }
    public string FormattedAutomaticAmount { get; set; } = string.Empty;

    /// <summary>What staff have to pay back by hand, because no gateway can.</summary>
    public decimal ManualAmount { get; set; }
    public string FormattedManualAmount { get; set; } = string.Empty;
    public List<ReturnRefundPreviewPartDto> Parts { get; set; } = [];
}
