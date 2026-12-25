using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Tax.Services;

namespace Merchello.Core.Returns.Services;

/// <summary>
/// Reads and writes the <see cref="ReturnRefundPlan"/> of a return. The recorded payments decide what was refunded: the
/// plan only says what was sent.
/// </summary>
internal static class ReturnRefundPlans
{
    public const string ExtendedDataKey = "Merchello:ReturnRefundPlan";

    /// <summary>
    /// EmailNotificationHandler recognises the refunds of a return by this start.
    /// </summary>
    internal const string KeyPrefix = "return-refund-";

    /// <summary>
    /// The first refund keeps the key that every return had before refunds could be divided.
    /// </summary>
    public static string GetIdempotencyKey(Guid returnId, int number) =>
        number <= 1 ? $"{KeyPrefix}{returnId:N}" : $"{KeyPrefix}{returnId:N}-{number}";

    /// <summary>
    /// The keys of the refunds of this plan that were certainly not made: refused, or staff said so.
    /// </summary>
    public static List<string> GetKeysNotMade(Guid returnId, ReturnRefundPlan plan) =>
        plan.Parts.Where(p => p.Status == ReturnRefundPartStatus.Failed).Select(p => GetIdempotencyKey(returnId, p.Number)).ToList();

    public static bool IsReturnRefund(Payment payment) =>
        payment.IdempotencyKey?.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// The plan with the latest state of every refund, or null when this return never sent one.
    /// </summary>
    /// <param name="ret">The return.</param>
    /// <param name="payments">All payments and refunds of its invoice.</param>
    /// <param name="otherReturns">The other returns of the same invoice, whose refunds are not this return's.</param>
    public static ReturnRefundPlan? Load(Return ret, IEnumerable<Payment> payments, IEnumerable<Return> otherReturns) =>
        LoadAll([ret, .. otherReturns], payments).GetValueOrDefault(ret.Id);

    /// <summary>
    /// The plans of all returns of an invoice. They are read together, because one recorded refund can settle only one
    /// refund of one return.
    /// </summary>
    private static Dictionary<Guid, ReturnRefundPlan> LoadAll(IReadOnlyList<Return> returns, IEnumerable<Payment> payments, Invoice? invoice = null)
    {
        var refunds = payments.Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund).ToList();
        Dictionary<Guid, ReturnRefundPlan> plans = [];
        Dictionary<Guid, Guid> owners = [];
        foreach (var ret in returns)
        {
            if (LoadParts(ret, refunds) is { } plan)
            {
                plans[ret.Id] = plan;
            }

            foreach (var refundPaymentId in (plans.GetValueOrDefault(ret.Id)?.Parts ?? []).Select(p => p.RefundPaymentId).Append(ret.RefundPaymentId).OfType<Guid>())
            {
                owners.TryAdd(refundPaymentId, ret.Id);
            }
        }

        var parts = plans.SelectMany(p => p.Value.Parts, (p, part) => (ReturnId: p.Key, Part: part)).ToList();
        foreach (var (returnId, part) in parts)
        {
            var key = GetIdempotencyKey(returnId, part.Number);
            var refund = refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, key, StringComparison.OrdinalIgnoreCase))
                         ?? refunds.FirstOrDefault(r => r.Id == part.RefundPaymentId);
            if (refund != null && owners.GetValueOrDefault(refund.Id, returnId) == returnId)
            {
                Link(returnId, part, refund);
            }
            else if (part.IsManual && part.Status == ReturnRefundPartStatus.Unconfirmed)
            {
                part.Status = ReturnRefundPartStatus.Failed;
            }
        }

        // The answer was lost, or staff have yet to confirm the part they pay by hand, but the same refund came in another
        // way: from the gateway's webhook or the order page
        foreach (var (returnId, part) in parts
                     .Where(p => p.Part.Status is ReturnRefundPartStatus.Unconfirmed or ReturnRefundPartStatus.AwaitingManualPayment)
                     .OrderBy(p => p.Part.SentUtc))
        {
            var refund = refunds
                .Where(r => r.PaymentSuccess &&
                            r.ParentPaymentId == part.PaymentId &&
                            Math.Abs(r.Amount) == part.Amount &&
                            r.DateCreated >= part.SentUtc &&
                            !IsReturnRefund(r) &&
                            !owners.ContainsKey(r.Id))
                .OrderBy(r => r.DateCreated)
                .FirstOrDefault();
            if (refund != null)
            {
                Link(returnId, part, refund);
            }
        }

        // The gateway said that it was not made. That refund is over: what is still owed is a new one, with a new key.
        invoice ??= returns.Select(r => r.Invoice).FirstOrDefault(i => i != null);
        foreach (var (returnId, part) in parts.Where(p => p.Part.Status == ReturnRefundPartStatus.Unconfirmed))
        {
            if (RefundAttempts.FindEnded(invoice, GetIdempotencyKey(returnId, part.Number)) != null)
            {
                part.Status = ReturnRefundPartStatus.Failed;
            }
        }

        return plans;

        void Link(Guid returnId, ReturnRefundPart part, Payment refund)
        {
            owners[refund.Id] = returnId;
            part.RefundPaymentId = refund.Id;
            part.Amount = Math.Abs(refund.Amount);
            part.Status = refund.PaymentSuccess ? ReturnRefundPartStatus.Refunded : ReturnRefundPartStatus.Failed;
        }
    }

    /// <summary>
    /// The saved plan, completed with the refunds that carry a key of this return but are not in it: they are from before
    /// refunds were planned.
    /// </summary>
    private static ReturnRefundPlan? LoadParts(Return ret, IEnumerable<Payment> refunds)
    {
        var plan = Read(ret);
        var known = plan?.Parts.Select(p => p.Number).ToHashSet() ?? [];
        foreach (var refund in refunds)
        {
            if (GetNumber(ret.Id, refund.IdempotencyKey) is { } number && known.Add(number))
            {
                plan ??= new ReturnRefundPlan { RestockingFee = ret.RestockingFee };
                plan.Parts.Add(new ReturnRefundPart
                {
                    Number = number,
                    PaymentId = refund.ParentPaymentId ?? Guid.Empty,
                    Amount = Math.Abs(refund.Amount),
                    SentUtc = refund.DateCreated
                });
                plan.Amount = Math.Max(plan.Amount, plan.Parts.Sum(p => p.Amount));
            }
        }

        return plan;
    }

    /// <summary>
    /// Whether money may have gone back without anyone knowing. A return is only in Processing while it is being
    /// settled, so one without a plan was left there by a refund that never finished.
    /// </summary>
    public static bool HasUnconfirmed(Return ret, ReturnRefundPlan? plan) =>
        plan != null ? plan.Unconfirmed.Any() : ret.Status == ReturnStatus.Processing;

    /// <summary>
    /// The refunds of the invoice that no return made: from the order page or straight from the gateway.
    /// </summary>
    /// <param name="since">Only refunds from this moment on.</param>
    /// <param name="payments">All payments and refunds of the invoice.</param>
    /// <param name="returns">All returns of the invoice.</param>
    public static decimal GetRefundedElsewhere(DateTime since, IEnumerable<Payment> payments, IReadOnlyList<Return> returns) =>
        GetRefundsElsewhere(since, payments, returns).Sum(p => Math.Abs(p.Amount));

    /// <inheritdoc cref="GetRefundedElsewhere"/>
    public static IEnumerable<Payment> GetRefundsElsewhere(DateTime since, IEnumerable<Payment> payments, IReadOnlyList<Return> returns)
    {
        var refundPaymentIds = LoadAll(returns, payments).Values
            .SelectMany(p => p.Parts)
            .Select(p => p.RefundPaymentId)
            .Concat(returns.Select(r => r.RefundPaymentId))
            .OfType<Guid>()
            .ToHashSet();
        return payments
            .Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund &&
                        p.PaymentSuccess &&
                        p.DateCreated >= since &&
                        !IsReturnRefund(p) &&
                        !refundPaymentIds.Contains(p.Id));
    }

    /// <summary>
    /// What these returns may have refunded without a clear answer, by payment. A refund that an older version left behind
    /// is under <see cref="Guid.Empty"/>, because nobody knows its payment.
    /// </summary>
    /// <param name="payments">All payments and refunds of the invoice.</param>
    /// <param name="returns">All returns of the invoice.</param>
    /// <param name="invoice">The invoice, which knows the refunds that the gateway did not make.</param>
    /// <param name="exceptReturnId">A return to leave out.</param>
    public static Dictionary<Guid, decimal> GetUnconfirmedByPayment(
        IReadOnlyList<Payment> payments,
        IReadOnlyList<Return> returns,
        Invoice? invoice,
        Guid? exceptReturnId = null)
    {
        var plans = LoadAll(returns, payments, invoice);
        return returns
            .Where(r => r.Id != exceptReturnId)
            .SelectMany(r => plans.TryGetValue(r.Id, out var plan)
                ? plan.Unconfirmed.Select(p => (p.PaymentId, p.Amount))
                : HasUnconfirmed(r, plan: null) ? [(Guid.Empty, r.RefundAmount)] : [])
            .GroupBy(p => p.Item1)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.Item2));
    }

    /// <summary>
    /// A copy of the return's ExtendedData with this plan in it.
    /// </summary>
    public static Dictionary<string, object> Write(Return ret, ReturnRefundPlan plan)
    {
        var extendedData = new Dictionary<string, object>(ret.ExtendedData);
        extendedData[ExtendedDataKey] = JsonSerializer.Serialize(plan);
        return extendedData;
    }

    /// <summary>
    /// The return's ExtendedData without personal data. The amounts, dates and payment ids of the plan stay, because
    /// without them a repeat of an open refund would not know what is still owed. The mark for the tax provider stays as
    /// well. The reasons that staff typed go.
    /// </summary>
    public static Dictionary<string, object> WithoutPersonalData(Return ret)
    {
        Dictionary<string, object> kept = [];
        if (ret.ExtendedData.ContainsKey(StoreCreditTaxReturn.ExtendedDataKey))
        {
            kept[StoreCreditTaxReturn.ExtendedDataKey] = true;
        }

        if (Read(ret) is { } plan)
        {
            plan.Parts.ForEach(p => p.Reason = null);
            kept[ExtendedDataKey] = JsonSerializer.Serialize(plan);
        }

        return kept;
    }

    /// <summary>
    /// A copy of the return's ExtendedData for a return that is cancelled: nothing is owed any more, and staff checked that
    /// an unconfirmed refund was not made.
    /// </summary>
    public static Dictionary<string, object> WriteCancelled(Return ret)
    {
        if (Read(ret) is not { } plan)
        {
            return new Dictionary<string, object>(ret.ExtendedData);
        }

        foreach (var part in plan.Unconfirmed.Concat(plan.AwaitingManualPayment).ToList())
        {
            part.Status = ReturnRefundPartStatus.Failed;
        }

        return Write(ret, plan);
    }

    /// <summary>
    /// Whether staff were asked about this refund of the return, and the gateway itself said since then that it was not
    /// made. The same answer of staff is then no news.
    /// </summary>
    public static bool IsKnownNotMade(Return ret, int number) =>
        Read(ret)?.Parts.Any(p => p.Number == number && p.Status == ReturnRefundPartStatus.Unconfirmed) == true &&
        RefundAttempts.FindEnded(ret.Invoice, GetIdempotencyKey(ret.Id, number)) is { State: RefundAttemptState.Refused };

    /// <summary>
    /// Whether this is the key of a second or later refund of a return.
    /// </summary>
    public static bool IsNumberedKey(string idempotencyKey) =>
        idempotencyKey.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase) &&
        idempotencyKey.LastIndexOf('-') > KeyPrefix.Length;

    private static ReturnRefundPlan? Read(Return ret)
    {
        if (!ret.ExtendedData.TryGetValue(ExtendedDataKey, out var raw) ||
            raw.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ReturnRefundPlan>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? GetNumber(Guid returnId, string? idempotencyKey)
    {
        var first = GetIdempotencyKey(returnId, 1);
        if (idempotencyKey?.StartsWith(first, StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        return idempotencyKey.Length == first.Length
            ? 1
            : int.TryParse(idempotencyKey.AsSpan(first.Length).TrimStart('-'), out var number) ? number : null;
    }
}
