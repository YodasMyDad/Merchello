namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Store settings DTO for Returns / RMA policy configuration in Backoffice Store Settings.
/// </summary>
public class StoreConfigurationReturnsDto
{
    public bool EnableCustomerSelfServiceReturns { get; set; } = true;

    public int ReturnWindowDays { get; set; } = 30;

    public bool RequireShippedForSelfService { get; set; } = true;

    public decimal DefaultRestockingFeePercentage { get; set; }

    public bool AllowRefundResolution { get; set; } = true;

    public bool AllowStoreCreditResolution { get; set; } = true;

    public bool AllowExchangeResolution { get; set; } = true;

    public bool AutoRestockResellableByDefault { get; set; } = true;

    public string? ReturnAddressOverride { get; set; }
}
