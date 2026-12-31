using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Returns.Models;

/// <summary>
/// A payment that a return can be refunded to.
/// </summary>
/// <param name="Payment">The captured payment.</param>
/// <param name="Available">What can still be refunded to it.</param>
/// <param name="IsManual">Staff pay its refund back by hand, because no gateway can make it.</param>
/// <param name="AllowsPartialRefund">Whether less than <paramref name="Available"/> can be refunded.</param>
internal sealed record ReturnRefundCandidate(Payment Payment, decimal Available, bool IsManual, bool AllowsPartialRefund)
{
    /// <summary>
    /// Divides an amount over the payments: the one with the most left first, then the oldest, so as few refunds as
    /// possible are made. Returns null when the payments cannot cover it.
    /// </summary>
    public static List<(ReturnRefundCandidate Candidate, decimal Amount)>? Divide(
        decimal amount,
        IEnumerable<ReturnRefundCandidate> candidates)
    {
        var largestFirst = candidates
            .OrderByDescending(c => c.Available)
            .ThenBy(c => c.Payment.DateCreated)
            .ThenBy(c => c.Payment.Id)
            .ToList();

        // A payment that can only be refunded in full may not fit behind the others, so it is also tried first
        return Fill(amount, largestFirst) ?? Fill(amount, largestFirst.OrderBy(c => c.AllowsPartialRefund));
    }

    private static List<(ReturnRefundCandidate Candidate, decimal Amount)>? Fill(
        decimal amount,
        IEnumerable<ReturnRefundCandidate> candidates)
    {
        List<(ReturnRefundCandidate, decimal)> parts = [];
        foreach (var candidate in candidates)
        {
            var part = Math.Min(amount, candidate.Available);
            if (part <= 0m || (part < candidate.Available && !candidate.AllowsPartialRefund))
            {
                continue;
            }

            parts.Add((candidate, part));
            amount -= part;
        }

        return amount <= 0m ? parts : null;
    }
}
