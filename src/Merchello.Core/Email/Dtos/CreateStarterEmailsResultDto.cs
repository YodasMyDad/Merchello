namespace Merchello.Core.Email.Dtos;

/// <summary>
/// Result DTO for creating starter email configurations.
/// </summary>
public class CreateStarterEmailsResultDto
{
    public int CreatedCount { get; set; }
    public int SkippedExistingCount { get; set; }
    public List<EmailConfigurationDto> CreatedConfigurations { get; set; } = [];
    public string Message { get; set; } = string.Empty;
}
