using System.ComponentModel.DataAnnotations.Schema;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Settings.Models;

/// <summary>
/// Persisted store-scoped configuration. Uses a singleton store key for now.
/// </summary>
public class MerchelloStore
{
    /// <summary>
    /// Internal marker indicating whether this instance was loaded from a persisted DB row
    /// rather than synthesized in-memory before initial save.
    /// </summary>
    [NotMapped]
    internal bool IsPersistedInDatabase { get; set; }

    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public string StoreKey { get; set; } = "default";

    public StoreMode StoreMode { get; set; } = StoreMode.Simple;

    public Guid? DefaultWarehouseId { get; set; }

    public bool SetupCompleted { get; set; }

    public DateTime? SetupCompletedUtc { get; set; }

    public bool GettingStartedDismissed { get; set; }

    public string? StoreCurrencyCode { get; set; }

    public string? DefaultShippingCountry { get; set; }

    public string InvoiceNumberPrefix { get; set; } = "INV-";

    public bool DisplayPricesIncTax { get; set; }

    public bool ShowStockLevels { get; set; }

    public int LowStockThreshold { get; set; } = 5;

    public string StoreName { get; set; } = string.Empty;

    public string? StoreEmail { get; set; }

    public string? StorePhone { get; set; }

    public Guid? StoreLogoMediaKey { get; set; }

    public string? StoreWebsiteUrl { get; set; }

    public string StoreAddress { get; set; } = string.Empty;

    public MerchelloStoreUcpSettings Ucp { get; set; } = new();

    public MerchelloStoreInvoiceRemindersSettings InvoiceReminders { get; set; } = new();

    public MerchelloStorePoliciesSettings Policies { get; set; } = new();

    public MerchelloStoreCheckoutSettings Checkout { get; set; } = new();

    public MerchelloStoreAbandonedCheckoutSettings AbandonedCheckout { get; set; } = new();

    public MerchelloStoreEmailSettings Email { get; set; } = new();

    public MerchelloStoreMcpSettings Mcp { get; set; } = new();

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;
}
