namespace Merchello.Core.Customers.Models;

/// <summary>
/// Strategy for resolving Umbraco <c>MemberKey</c> during customer merge.
/// </summary>
public enum MergeMemberKeyStrategy
{
    /// <summary>
    /// Keeps the target customer's MemberKey (or adopts the source's MemberKey when target has none).
    /// </summary>
    KeepTarget = 0,

    /// <summary>
    /// Adopts the source customer's MemberKey on the surviving target customer.
    /// </summary>
    TakeSource = 1,

    /// <summary>
    /// Clears the linked MemberKey on the surviving target customer.
    /// </summary>
    Clear = 2
}
