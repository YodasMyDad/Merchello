namespace Merchello.Core.Settings.Dtos;

public class StoreConfigurationCheckoutDto
{
    public Guid? HeaderBackgroundImageMediaKey { get; set; }

    public string? HeaderBackgroundImageUrl { get; set; }

    public string? HeaderBackgroundColor { get; set; }

    public string LogoPosition { get; set; } = "Left";

    public int LogoMaxWidth { get; set; } = 200;

    public string ExpressCheckoutLayout { get; set; } = "Auto";

    public string PrimaryColor { get; set; } = "#000000";

    public string AccentColor { get; set; } = "#0066FF";

    public string BackgroundColor { get; set; } = "#FFFFFF";

    public string TextColor { get; set; } = "#333333";

    public string ErrorColor { get; set; } = "#DC2626";

    public string HeadingFontFamily { get; set; } = "system-ui";

    public string BodyFontFamily { get; set; } = "system-ui";

    public bool BillingPhoneRequired { get; set; } = true;

    public bool RequireMarketingDoubleOptIn { get; set; }

    public string GuestCheckoutPolicy { get; set; } = "AllowGuest";

    public string CompanyFieldMode { get; set; } = "Optional";

    public bool ShowAddressTwoField { get; set; } = true;

    public bool ShowMarketingOptIn { get; set; } = true;

    public bool DefaultMarketingOptIn { get; set; }

    public bool HideGiftCardInputWhenUnused { get; set; }

    public bool ShowOrderNotes { get; set; }

    public bool ShowDeliveryInstructions { get; set; }

    public bool ShowGiftOptions { get; set; }

    public string? ConfirmationRedirectUrl { get; set; }

    public string? CustomScriptUrl { get; set; }

    public StoreConfigurationOrderTermsDto OrderTerms { get; set; } = new();
}
