namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Why a hold is placed. Kept with the hold and shown to staff only.
/// </summary>
/// <param name="Reason">The reason given, if any.</param>
/// <param name="StaffName">The member of staff who placed the hold, or null when something else did.</param>
internal sealed record OrderHoldDetails(string? Reason, string? StaffName);
