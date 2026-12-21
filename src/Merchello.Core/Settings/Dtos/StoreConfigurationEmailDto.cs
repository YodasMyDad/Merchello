namespace Merchello.Core.Settings.Dtos;

public class StoreConfigurationEmailDto
{
    public string? DefaultFromAddress { get; set; }

    public string? DefaultFromName { get; set; }

    public string? DefaultReplyToAddress { get; set; }

    public Guid? HeaderLogoMediaKey { get; set; }

    public string? HeaderBackgroundColor { get; set; }

    public int LogoMaxWidth { get; set; } = 150;

    public string? DefaultFooterText { get; set; }

    public List<StoreConfigurationEmailSocialLinkDto> SocialLinks { get; set; } = [];

    public StoreConfigurationEmailThemeDto Theme { get; set; } = new();
}
