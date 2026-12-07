using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for executing a customer merge operation.
/// </summary>
public class MergeCustomersParameters
{
    public required Guid SourceCustomerId { get; set; }

    public required Guid TargetCustomerId { get; set; }

    public MergeMemberKeyStrategy? MemberKeyStrategy { get; set; }

    public MergeMarketingStrategy MarketingStrategy { get; set; } = MergeMarketingStrategy.OptInIfEither;

    public MergeAccountTermsStrategy AccountTermsStrategy { get; set; } = MergeAccountTermsStrategy.KeepTarget;

    public MergeNotesStrategy NotesStrategy { get; set; } = MergeNotesStrategy.AppendSource;

    public bool ReSignDownloadLinks { get; set; } = true;

    public Guid? ActorUserId { get; set; }

    public string? ActorUserName { get; set; }

    public string? ActorUserEmail { get; set; }
}
