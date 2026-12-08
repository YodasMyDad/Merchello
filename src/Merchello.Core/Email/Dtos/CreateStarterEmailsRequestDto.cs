namespace Merchello.Core.Email.Dtos;

/// <summary>
/// Request DTO for idempotently creating built-in starter email configurations.
/// </summary>
public class CreateStarterEmailsRequestDto
{
    /// <summary>
    /// Whether newly created starter configurations should be enabled immediately.
    /// Defaults to false so merchants can review recipients and branding before turning emails live.
    /// </summary>
    public bool EnableByDefault { get; set; }

    /// <summary>
    /// Optional subset of topics to create. When empty/null, creates all core starter email configurations.
    /// </summary>
    public List<string>? Topics { get; set; }
}
