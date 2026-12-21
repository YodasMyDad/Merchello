using Merchello.Core.Accounting;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Email;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Settings.Models;

/// <summary>
/// Runtime snapshot with DB-backed store settings merged with infrastructure appsettings.
/// </summary>
public class MerchelloStoreRuntimeSettings
{
    public StoreMode StoreMode { get; init; } = StoreMode.Simple;

    public bool IsSimpleMode => StoreMode == StoreMode.Simple;

    public Guid? DefaultWarehouseId { get; init; }

    public bool SetupCompleted { get; init; }

    public DateTime? SetupCompletedUtc { get; init; }

    public bool GettingStartedDismissed { get; init; }

    public MerchelloSettings Merchello { get; init; } = new();

    public CheckoutSettings Checkout { get; init; } = new();

    public AbandonedCheckoutSettings AbandonedCheckout { get; init; } = new();

    public InvoiceReminderSettings InvoiceReminders { get; init; } = new();

    public EmailSettings Email { get; init; } = new();

    public ProtocolSettings Protocols { get; init; } = new();

    public MerchelloStorePoliciesSettings Policies { get; init; } = new();

    public MerchelloStoreUcpSettings Ucp { get; init; } = new();

    public MerchelloStoreMcpSettings Mcp { get; init; } = new();

    public MerchelloStoreReviewsSettings Reviews { get; init; } = new();

    public MerchelloStoreReturnsSettings Returns { get; init; } = new();

    public MerchelloStoreBackInStockSettings BackInStock { get; init; } = new();
}
