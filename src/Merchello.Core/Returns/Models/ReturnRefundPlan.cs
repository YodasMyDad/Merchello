using System.Text.Json.Serialization;

namespace Merchello.Core.Returns.Models;

/// <summary>
/// How the refund of a return is divided over the payments of its order. Saved on the return before the first refund is
/// sent, so that a repeat sends only what is missing.
/// </summary>
internal sealed class ReturnRefundPlan
{
    /// <summary>The whole refund, in the currency of the return.</summary>
    public decimal Amount { get; set; }

    public decimal RestockingFee { get; set; }

    public List<ReturnRefundPart> Parts { get; set; } = [];

    [JsonIgnore]
    public IEnumerable<ReturnRefundPart> Refunded => Parts.Where(p => p.Status == ReturnRefundPartStatus.Refunded);

    [JsonIgnore]
    public IEnumerable<ReturnRefundPart> Unconfirmed => Parts.Where(p => p.Status == ReturnRefundPartStatus.Unconfirmed);

    /// <summary>What staff still have to pay back by hand.</summary>
    [JsonIgnore]
    public IEnumerable<ReturnRefundPart> AwaitingManualPayment => Parts.Where(p => p.Status == ReturnRefundPartStatus.AwaitingManualPayment);

    /// <summary>What went back, or may have gone back.</summary>
    [JsonIgnore]
    public decimal CommittedAmount => Refunded.Concat(Unconfirmed).Sum(p => p.Amount);

    /// <summary>Whether the refund was started, so that a repeat has to finish it.</summary>
    [JsonIgnore]
    public bool IsStarted => Parts.Any(p => p.Status != ReturnRefundPartStatus.Failed);

    [JsonIgnore]
    public bool IsFullyRefunded => Refunded.Any() && !Unconfirmed.Any() && Refunded.Sum(p => p.Amount) >= Amount;
}
