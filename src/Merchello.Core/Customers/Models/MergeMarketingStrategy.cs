namespace Merchello.Core.Customers.Models;

/// <summary>
/// Strategy for resolving <c>AcceptsMarketing</c> during customer merge.
/// </summary>
public enum MergeMarketingStrategy
{
    /// <summary>
    /// Opts the surviving customer in if either source or target accepted marketing and neither opted out after that.
    /// </summary>
    OptInIfEither = 0,

    /// <summary>
    /// Preserves the target customer's marketing preference.
    /// </summary>
    KeepTarget = 1,

    /// <summary>
    /// Uses the source customer's marketing preference.
    /// </summary>
    TakeSource = 2
}
