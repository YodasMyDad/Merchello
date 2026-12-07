using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Conflict resolution options for merging a source customer into a surviving target customer.
/// </summary>
public class CustomerMergeConflictResolutionDto
{
    /// <summary>
    /// Explicit strategy when both customers have different non-null MemberKeys.
    /// When omitted (null) and only one customer has a MemberKey, that key is preserved automatically.
    /// </summary>
    public MergeMemberKeyStrategy? MemberKeyStrategy { get; set; }

    public MergeMarketingStrategy MarketingStrategy { get; set; } = MergeMarketingStrategy.OptInIfEither;

    public MergeAccountTermsStrategy AccountTermsStrategy { get; set; } = MergeAccountTermsStrategy.KeepTarget;

    public MergeNotesStrategy NotesStrategy { get; set; } = MergeNotesStrategy.AppendSource;

    /// <summary>
    /// When true (default), re-signs HMAC download tokens for all migrated digital download links
    /// so existing links remain valid under the target customer ID.
    /// </summary>
    public bool ReSignDownloadLinks { get; set; } = true;
}
