namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Configuration settings for the Merchello checkout.
/// Configured via appsettings.json under "Merchello:Checkout".
/// </summary>
public class CheckoutSettings
{
    // === Header/Banner ===

    /// <summary>
    /// Banner image URL (1000x400px recommended).
    /// </summary>
    public string? HeaderBackgroundImageUrl { get; set; }

    /// <summary>
    /// Fallback background color if no image is set.
    /// </summary>
    public string? HeaderBackgroundColor { get; set; }

    // === Logo ===

    /// <summary>
    /// Logo position in the header.
    /// </summary>
    public LogoPosition LogoPosition { get; set; } = LogoPosition.Left;

    /// <summary>
    /// Maximum width of the logo in pixels.
    /// </summary>
    public int LogoMaxWidth { get; set; } = 200;

    /// <summary>
    /// Controls the column layout of Express Checkout wallet buttons on the checkout page.
    /// Defaults to <see cref="ExpressCheckoutLayout.Auto"/>.
    /// </summary>
    public ExpressCheckoutLayout ExpressCheckoutLayout { get; set; } = ExpressCheckoutLayout.Auto;

    // === Colors ===

    /// <summary>
    /// Primary brand color (buttons, links).
    /// </summary>
    public string PrimaryColor { get; set; } = "#000000";

    /// <summary>
    /// Accent color for highlights and focus states.
    /// </summary>
    public string AccentColor { get; set; } = "#0066FF";

    /// <summary>
    /// Page background color.
    /// </summary>
    public string BackgroundColor { get; set; } = "#FFFFFF";

    /// <summary>
    /// Main text color.
    /// </summary>
    public string TextColor { get; set; } = "#333333";

    /// <summary>
    /// Error message color.
    /// </summary>
    public string ErrorColor { get; set; } = "#DC2626";

    // === Typography ===

    /// <summary>
    /// Font family for headings.
    /// </summary>
    public string HeadingFontFamily { get; set; } = "system-ui";

    /// <summary>
    /// Font family for body text.
    /// </summary>
    public string BodyFontFamily { get; set; } = "system-ui";

    // === Behavior ===

    /// <summary>
    /// Whether billing phone number is required during checkout.
    /// </summary>
    public bool BillingPhoneRequired { get; set; } = true;

    /// <summary>
    /// When true, storefront marketing opt-ins enter PendingConfirmation status and require
    /// the customer to click a signed confirmation email link before AcceptsMarketing becomes true (GDPR double opt-in).
    /// Defaults to false (single opt-in) for backward compatibility.
    /// </summary>
    public bool RequireMarketingDoubleOptIn { get; set; }

    /// <summary>
    /// Controls whether shoppers can check out as guests or must sign in / create an account.
    /// Defaults to <see cref="GuestCheckoutPolicy.AllowGuest"/>.
    /// </summary>
    public GuestCheckoutPolicy GuestCheckoutPolicy { get; set; } = GuestCheckoutPolicy.AllowGuest;

    /// <summary>
    /// Controls whether the Company field on checkout addresses is hidden, optional (default), or required.
    /// </summary>
    public CheckoutFieldRequirement CompanyFieldMode { get; set; } = CheckoutFieldRequirement.Optional;

    /// <summary>
    /// Controls whether the Address Line 2 (apartment/suite) field is shown on checkout addresses. Defaults to true.
    /// </summary>
    public bool ShowAddressTwoField { get; set; } = true;

    /// <summary>
    /// Controls whether the marketing opt-in checkbox is shown in checkout. Defaults to true.
    /// </summary>
    public bool ShowMarketingOptIn { get; set; } = true;

    /// <summary>
    /// Controls whether the marketing opt-in checkbox is pre-checked by default for new guests. Defaults to false.
    /// </summary>
    public bool DefaultMarketingOptIn { get; set; }

    /// <summary>
    /// When true, hides the checkout gift card code input unless the store has active gift cards or one is already applied.
    /// Defaults to false (always shown) for backward compatibility.
    /// </summary>
    public bool HideGiftCardInputWhenUnused { get; set; }

    /// <summary>
    /// Controls whether shoppers can enter a customer order note during checkout. Defaults to false (opt-in).
    /// </summary>
    public bool ShowOrderNotes { get; set; }

    /// <summary>
    /// Controls whether shoppers can enter delivery instructions during checkout. Defaults to false (opt-in).
    /// </summary>
    public bool ShowDeliveryInstructions { get; set; }

    /// <summary>
    /// Controls whether shoppers can mark an order as a gift and include a gift message during checkout. Defaults to false (opt-in).
    /// </summary>
    public bool ShowGiftOptions { get; set; }

    /// <summary>
    /// Backward-compatible alias for BillingPhoneRequired.
    /// </summary>
    public bool RequirePhone
    {
        get => BillingPhoneRequired;
        set => BillingPhoneRequired = value;
    }

    /// <summary>
    /// URL to redirect to after order confirmation.
    /// If set, user is redirected with invoice number in query string.
    /// </summary>
    public string? ConfirmationRedirectUrl { get; set; }

    /// <summary>
    /// Optional order terms configuration. When set, displays terms text and/or
    /// an agreement checkbox above the place order button.
    /// Supports {key:Label} link tokens that open a side-pane modal.
    /// </summary>
    public OrderTermsSettings? OrderTerms { get; set; }

    // === Session Timeout ===

    /// <summary>
    /// Sliding timeout in minutes. Session expires after this period of inactivity.
    /// Each access resets this timer. Default: 30 minutes.
    /// Set to 0 to disable sliding expiration (use absolute timeout only).
    /// </summary>
    public int SessionSlidingTimeoutMinutes { get; set; } = 30;

    /// <summary>
    /// Absolute timeout in minutes. Maximum session lifetime regardless of activity.
    /// Prevents indefinite sessions for very active users. Default: 240 minutes (4 hours).
    /// Set to 0 to disable absolute timeout (use sliding timeout only).
    /// </summary>
    public int SessionAbsoluteTimeoutMinutes { get; set; } = 240;

    /// <summary>
    /// Whether to log warnings when checkout sessions expire.
    /// Useful for monitoring abandoned checkout rates. Default: true.
    /// </summary>
    public bool LogSessionExpirations { get; set; } = true;

    // === Unpaid Checkout Invoice Expiration ===

    /// <summary>
    /// Hours after which an unpaid, unconfirmed checkout ghost invoice (with zero payments
    /// and unpublished deferred notifications) is automatically cancelled and its reserved
    /// inventory released. Default: 24 hours. Set to 0 to disable automatic expiration.
    /// </summary>
    public int UnpaidInvoiceExpirationHours { get; set; } = 24;

    /// <summary>
    /// Interval in minutes between unpaid checkout invoice cleanup sweeps. Default: 15 minutes.
    /// </summary>
    public int UnpaidInvoiceExpirationIntervalMinutes { get; set; } = 15;

    // === Anonymous Basket Cleanup ===

    /// <summary>
    /// Days after which inactive anonymous baskets (CustomerId == null) with no active
    /// abandoned checkout recovery link or unpaid checkout invoice are purged.
    /// Default: 30 days (aligned with MerchBasketId cookie lifetime). Set to 0 to disable cleanup.
    /// </summary>
    public int AnonymousBasketRetentionDays { get; set; } = 30;

    /// <summary>
    /// Interval in hours between anonymous basket cleanup sweeps. Default: 6 hours.
    /// </summary>
    public int BasketCleanupIntervalHours { get; set; } = 6;

    // === Custom Scripts ===

    /// <summary>
    /// URL to a custom JavaScript file loaded in the checkout.
    /// Use this to add analytics tracking (GTM, Facebook Pixel, etc.), A/B testing, or other custom scripts.
    /// The script can listen to checkout events via window.MerchelloCheckout.on('event', callback).
    /// Set it in the Backoffice: Merchello, Store Settings, Checkout, Flow &amp; Recovery, Custom Script URL
    /// (for example <c>/js/checkout-analytics.js</c>). A value in appsettings.json is not used once the store settings are saved.
    /// </summary>
    public string? CustomScriptUrl { get; set; }
}
