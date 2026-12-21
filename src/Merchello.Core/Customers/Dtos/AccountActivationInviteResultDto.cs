namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Outcome summary for sending single or bulk migrated customer account activation invites.
/// </summary>
public class AccountActivationInviteResultDto
{
    public int TotalRequested { get; set; }
    public int EligibleCount { get; set; }
    public int SentCount { get; set; }
    public int SkippedAlreadyLinkedCount { get; set; }
    public int SkippedInvalidEmailCount { get; set; }
    public int SkippedAlreadyInvitedCount { get; set; }
    public int SkippedOutOfScopeCount { get; set; }
    public int FailedCount { get; set; }
    public bool HasMoreEligible { get; set; }
    public bool HasEnabledEmailTemplate { get; set; }
    public string? EmailTemplateWarning { get; set; }
    public List<string> Errors { get; set; } = [];
}
