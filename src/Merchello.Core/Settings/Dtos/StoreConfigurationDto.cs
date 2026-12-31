namespace Merchello.Core.Settings.Dtos;

public class StoreConfigurationDto
{
    public string StoreKey { get; set; } = "default";

    /// <summary>
    /// Identifies the settings as they were loaded. When it is sent back in a full save and the settings changed in
    /// the meantime, the save is refused. Leave it out to replace all settings without this check.
    /// </summary>
    public string? Version { get; set; }

    public StoreConfigurationStorePanelDto Store { get; set; } = new();

    public StoreConfigurationInvoiceRemindersDto InvoiceReminders { get; set; } = new();

    public StoreConfigurationPoliciesDto Policies { get; set; } = new();

    public StoreConfigurationCheckoutDto Checkout { get; set; } = new();

    public StoreConfigurationAbandonedCheckoutDto AbandonedCheckout { get; set; } = new();

    public StoreConfigurationEmailDto Email { get; set; } = new();

    public StoreConfigurationUcpDto Ucp { get; set; } = new();

    public StoreConfigurationMcpDto Mcp { get; set; } = new();

    public StoreConfigurationReviewsDto Reviews { get; set; } = new();

    public StoreConfigurationReturnsDto Returns { get; set; } = new();

    public StoreConfigurationBackInStockDto BackInStock { get; set; } = new();
}
