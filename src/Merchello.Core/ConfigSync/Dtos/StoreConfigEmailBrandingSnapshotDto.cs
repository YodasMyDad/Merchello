using Merchello.Core.Email.Models;
using Merchello.Core.Settings.Models;

namespace Merchello.Core.ConfigSync.Dtos;

/// <summary>
/// Exported non-secret, zero-PII store email branding snapshot for ConfigSync (uSync / Deploy / JSON).
/// </summary>
public class StoreConfigEmailBrandingSnapshotDto
{
    public Guid? HeaderLogoMediaKey { get; set; }

    public string? HeaderBackgroundColor { get; set; }

    public int LogoMaxWidth { get; set; } = 150;

    public string? DefaultFooterText { get; set; }

    public List<EmailSocialLink> SocialLinks { get; set; } = [];

    public MerchelloStoreEmailThemeSettings Theme { get; set; } = new();
}
