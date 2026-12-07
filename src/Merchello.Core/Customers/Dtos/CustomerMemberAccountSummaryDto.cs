namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Non-secret summary of a linked Umbraco Member account included in privacy summaries and DSAR exports.
/// </summary>
public class CustomerMemberAccountSummaryDto
{
    public Guid MemberKey { get; set; }

    public string? Username { get; set; }

    public string? Email { get; set; }

    public string? Name { get; set; }

    public bool IsApproved { get; set; }

    public bool IsLockedOut { get; set; }

    public DateTime CreateDate { get; set; }

    public DateTime? LastLoginDate { get; set; }
}
