namespace Merchello.Core.Subscriptions.Dtos;

public class SubscriptionProviderCapabilitiesDto
{
    public bool SupportsPause { get; set; }
    public bool SupportsQuantityChange { get; set; }
    public bool SupportsCustomerPortal { get; set; }
    public bool SupportsTrialPeriods { get; set; }
    public bool SupportsCancelAtPeriodEnd { get; set; }
    public bool SupportsSkipNextBilling { get; set; }
    public bool SupportsPaymentMethodChange { get; set; }
}
