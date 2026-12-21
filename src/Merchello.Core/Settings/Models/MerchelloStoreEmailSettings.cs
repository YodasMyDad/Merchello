using Merchello.Core.Email.Models;

namespace Merchello.Core.Settings.Models;

public class MerchelloStoreEmailSettings
{
    public string? DefaultFromAddress { get; set; }

    public string? DefaultFromName { get; set; }

    public string? DefaultReplyToAddress { get; set; }

    public Guid? HeaderLogoMediaKey { get; set; }

    public string? HeaderBackgroundColor { get; set; }

    public int LogoMaxWidth { get; set; } = 150;

    public string? DefaultFooterText { get; set; }

    public List<EmailSocialLink> SocialLinks { get; set; } = [];

    public MerchelloStoreEmailThemeSettings Theme { get; set; } = new();
}
