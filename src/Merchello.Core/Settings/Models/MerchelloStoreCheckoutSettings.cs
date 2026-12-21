using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Settings.Models;

public class MerchelloStoreCheckoutSettings
{
    public Guid? HeaderBackgroundImageMediaKey { get; set; }

    public string? HeaderBackgroundColor { get; set; }

    public LogoPosition LogoPosition { get; set; } = LogoPosition.Left;

    public int LogoMaxWidth { get; set; } = 200;

    public ExpressCheckoutLayout ExpressCheckoutLayout { get; set; } = ExpressCheckoutLayout.Auto;

    public string PrimaryColor { get; set; } = "#000000";

    public string AccentColor { get; set; } = "#0066FF";

    public string BackgroundColor { get; set; } = "#FFFFFF";

    public string TextColor { get; set; } = "#333333";

    public string ErrorColor { get; set; } = "#DC2626";

    public string HeadingFontFamily { get; set; } = "system-ui";

    public string BodyFontFamily { get; set; } = "system-ui";

    public bool BillingPhoneRequired { get; set; } = true;

    public bool RequireMarketingDoubleOptIn { get; set; }

    public GuestCheckoutPolicy GuestCheckoutPolicy { get; set; } = GuestCheckoutPolicy.AllowGuest;

    public CheckoutFieldRequirement CompanyFieldMode { get; set; } = CheckoutFieldRequirement.Optional;

    public bool ShowAddressTwoField { get; set; } = true;

    public bool ShowMarketingOptIn { get; set; } = true;

    public bool DefaultMarketingOptIn { get; set; }

    public bool HideGiftCardInputWhenUnused { get; set; }

    public bool ShowOrderNotes { get; set; }

    public bool ShowDeliveryInstructions { get; set; }

    public bool ShowGiftOptions { get; set; }

    public string? ConfirmationRedirectUrl { get; set; }

    public string? CustomScriptUrl { get; set; }

    public OrderTermsSettings OrderTerms { get; set; } = new()
    {
        ShowCheckbox = false,
        CheckboxText = "I agree to the {terms:Terms & Conditions} and {privacy:Privacy Policy}",
        CheckboxRequired = false
    };
}
