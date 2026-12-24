using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// Random journeys, checked against a ledger that this test keeps itself from what it did. It compares the cards before
/// and after every step: what may change a card, and what may not. <see cref="PurchasedGiftCardJourneyTests"/> only
/// checks the state after each step. Run other seeds with MERCHELLO_LEDGER_SEEDS=first-last.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardLedgerTests(ServiceTestFixture fixture, ITestOutputHelper output) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    private const int BlockCount = 16;

    public static IEnumerable<object[]> Blocks => Enumerable.Range(0, BlockCount).Select(n => new object[] { n });

    private readonly SortedDictionary<string, int> _seen = [];

    private sealed class Pay
    {
        public required string Id { get; init; }
        public required decimal Amount { get; init; }
        public decimal Back { get; set; }
        public bool IsOpen { get; set; }
        public bool WasDisputed { get; set; }
    }

    [Theory]
    [MemberData(nameof(Blocks))]
    public async Task RandomJourneys_CardsFollowTheMoney(int block)
    {
        var range = (Environment.GetEnvironmentVariable("MERCHELLO_LEDGER_SEEDS") ?? "0-159").Split('-').Select(int.Parse).ToArray();
        var failures = new List<string>();
        for (var seed = range[0] + block; seed <= range[1]; seed += BlockCount)
        {
            try
            {
                if (await RunAsync(seed) is { } failure)
                {
                    failures.Add(failure);
                }
            }
            catch (Exception ex)
            {
                failures.Add($"seed {seed} THREW {ex.GetType().Name}: {ex.Message[..Math.Min(300, ex.Message.Length)]}");
            }
        }

        output.WriteLine(string.Join(", ", _seen.Select(x => $"{x.Key}={x.Value}")));
        failures.ShouldBeEmpty($"{failures.Count} FAILURES\n@@ " + string.Join("\n@@ ", failures));
    }

    /// <summary>
    /// Journeys in which money went back again while a card waited for the decision of staff. Staff then activated it.
    /// </summary>
    [Theory]
    [InlineData(836)]
    [InlineData(843)]
    [InlineData(854)]
    public async Task MoreMoneyBackBeforeStaffDecide_TheDecisionStands(int seed) => (await RunAsync(seed)).ShouldBeNull();

    private void Seen(string what) => _seen[what] = _seen.GetValueOrDefault(what) + 1;

    private async Task<string?> RunAsync(int seed)
    {
        Seen("journeys");
        var random = new Random(seed * 7919 + 17);
        T Pick<T>(params T[] from) => from[random.Next(from.Length)];
        var builder = Fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var option = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var isForeign = seed % 3 == 1;
        var shipping = Pick(0m, 0m, 6m);
        var taxRate = Pick(0m, 20m);
        var plans = Enumerable.Range(0, random.Next(1, 4)).Select(i => (
            Cards: i == 0 || random.Next(2) == 0 ? new[] { (Face: Pick(20m, 50m, 80m), Count: random.Next(1, 4)) } : [],
            Second: random.Next(4) == 0 ? 35m : 0m,
            Jacket: random.Next(3) == 0 ? 0m : Pick(10m, 30m, 50m, 100m))).ToList();
        var goods = plans.Sum(p => p.Cards.Sum(c => c.Face * c.Count) + p.Second + p.Jacket);
        var tax = (plans.Sum(p => p.Jacket) + shipping) * taxRate / 100m;
        var total = goods + shipping + tax;
        var invoice = builder.CreateInvoice(total: total, customer: builder.CreateCustomer($"ledger{seed}@example.com"));
        invoice.SubTotal = invoice.AdjustedSubTotal = goods;
        invoice.Tax = tax;
        if (isForeign)
        {
            invoice.CurrencyCode = "EUR";
            invoice.StoreCurrencyCode = "GBP";
            invoice.PricingExchangeRate = 0.8537m;
        }

        var ids = new List<Guid>();
        foreach (var (plan, i) in plans.Select((p, i) => (p, i)))
        {
            var order = builder.CreateOrder(invoice, warehouse, option, OrderStatus.ReadyToFulfill);
            ids.Add(order.Id);
            foreach (var (face, count) in plan.Cards)
            {
                builder.CreateLineItem(order, null, name: $"Card{face:0}", quantity: count, amount: face, taxRate: 0m).LineItemType = LineItemType.GiftCard;
            }

            if (plan.Second > 0m)
            {
                builder.CreateLineItem(order, null, name: "Card35", quantity: 1, amount: plan.Second, taxRate: 0m).LineItemType = LineItemType.GiftCard;
            }

            if (plan.Jacket > 0m)
            {
                builder.CreateLineItem(order, null, name: "Jacket", quantity: 1, amount: plan.Jacket, taxRate: taxRate);
            }

            if (i == 0)
            {
                order.ShippingCost = shipping;
            }
        }

        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        var log = new StringBuilder($"seed {seed} [{string.Join(" | ", plans.Select(p => $"{string.Join("+", p.Cards.Select(c => $"{c.Count}x{c.Face:0}"))} {(p.Second > 0 ? "+1x35 " : "")}J{p.Jacket:0}"))}] total {total} {(isForeign ? "EUR" : "GBP")}: ");
        var pays = new List<Pay>();
        var decided = new HashSet<Guid>();
        var hasDecision = false;
        var payments = Fixture.GetService<IPaymentService>();
        var cardsService = Fixture.GetService<IGiftCardService>();
        var purchased = Fixture.GetService<IPurchasedGiftCardService>();
        var currency = isForeign ? "EUR" : "GBP";
        for (var step = 0; step < 26; step++)
        {
            // In a fixed order, or a seed is another journey each time.
            var orders = (await GetOrdersAsync(invoice)).OrderBy(o => ids.IndexOf(o.Id)).ToList();
            var before = (await GetCardsAsync(invoice))
                .OrderBy(c => orders.FindIndex(o => o.LineItems!.Any(l => l.Id == c.SourceLineItemId)))
                .ThenBy(c => c.InitialBalance)
                .ThenBy(c => c.IssuanceIndex)
                .ToList();
            var order = orders[random.Next(orders.Count)];
            var paid = pays.Sum(p => p.Amount);
            var backBefore = pays.Sum(p => p.Back);
            var kind = "";
            Guid? touched = null;
            switch (random.Next(14))
            {
                case 0 when order.Status == OrderStatus.ReadyToFulfill:
                    kind = "hold";
                    if (!(await Fixture.GetService<IOrderHoldService>().PlaceAsync(new PlaceOrderHoldParameters { OrderId = order.Id, Reason = "?" })).Success) kind = "";
                    break;
                case 1 or 2 when orders.Any(o => o.Status == OrderStatus.OnHold):
                    order = orders.First(o => o.Status == OrderStatus.OnHold);
                    var hold = (await Fixture.GetService<IOrderHoldService>().GetHoldsAsync(invoice.Id)).FirstOrDefault(h => h.OrderId == order.Id);
                    if (hold != null && (await Fixture.GetService<IOrderHoldService>().ReleaseAsync(new ReleaseOrderHoldParameters
                        {
                            OrderId = order.Id, HoldVersion = hold.Version, AcknowledgedWarnings = hold.Warnings, Reason = "ok"
                        })).Success) kind = "release";
                    break;
                case 1 or 2 or 3 or 4 when paid < total || (paid < total * 1.5m && random.Next(12) == 0):
                    kind = "pay";
                    var amount = paid >= total ? Pick(total, 50m) : random.Next(4) == 0 && total - paid > 20m ? 20m : total - paid;
                    var pay = new Pay { Id = $"pi_{seed}_{pays.Count}_{invoice.Id:N}", Amount = amount };
                    var recorded = await payments.RecordPaymentAsync(new RecordPaymentParameters
                    {
                        InvoiceId = invoice.Id, ProviderAlias = "stripe", CurrencyCode = currency, TransactionId = pay.Id, Amount = amount
                    });
                    if (recorded.Success) pays.Add(pay);
                    else kind = "";
                    log.Append($"pay{amount:0.##} ");
                    break;
                case 5 or 6 when pays.Any(p => p.Amount > p.Back):
                    var from = pays.Where(p => p.Amount > p.Back).OrderBy(_ => random.Next()).First();
                    var left = from.Amount - from.Back;
                    var wanted = Math.Min(left, Pick(left, 5m, 10m, 20m, 30m, 50m, 80m, 100m, 35m));
                    var webhook = new RecordWebhookRefundParameters
                    {
                        ProviderAlias = "stripe", OriginalTransactionId = from.Id, RefundTransactionId = $"re_{seed}_{step}_{invoice.Id:N}", Amount = wanted, InvoiceId = invoice.Id, CurrencyCode = currency
                    };
                    var refunded = await payments.RecordWebhookRefundAsync(webhook);
                    if (refunded.Success)
                    {
                        from.Back += wanted;
                        kind = "back";
                        log.Append($"refund{wanted:0.##} ");
                        if (random.Next(3) == 0)
                        {
                            await payments.RecordWebhookRefundAsync(webhook);
                            log.Append("(again) ");
                        }
                    }
                    break;
                case 7 or 8 when pays.Count > 0:
                    var disputed = pays.FirstOrDefault(p => p.IsOpen) ?? pays[random.Next(pays.Count)];
                    if (disputed.WasDisputed && !disputed.IsOpen) break;
                    var outcome = disputed.IsOpen ? Pick("won", "lost", "lost") : random.Next(5) == 0 ? "lost" : null;
                    decimal? part = outcome == "lost" && random.Next(2) == 0 ? Pick(10m, 30m, 50m) : null;
                    var parameters = new RecordPaymentDisputeParameters
                    {
                        ProviderAlias = "stripe", DisputeId = $"dp_{disputed.Id}", OriginalTransactionId = disputed.Id, InvoiceId = invoice.Id,
                        IsResolved = outcome != null, Outcome = outcome, CurrencyCode = currency, Amount = part
                    };
                    (await payments.RecordPaymentDisputeAsync(parameters)).Success.ShouldBeTrue();
                    log.Append($"dispute-{outcome ?? "open"}{part:0.##} ");
                    disputed.WasDisputed = true;
                    disputed.IsOpen = outcome == null;
                    kind = outcome switch { null => "open", "won" => "won", _ => "back" };
                    if (outcome == "lost") disputed.Back += Math.Min(part ?? decimal.MaxValue, disputed.Amount - disputed.Back);
                    if (random.Next(3) == 0)
                    {
                        await payments.RecordPaymentDisputeAsync(parameters);
                        log.Append("(again) ");
                    }
                    else if (outcome != null && random.Next(3) == 0)
                    {
                        await payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
                        {
                            ProviderAlias = "stripe", DisputeId = parameters.DisputeId, OriginalTransactionId = disputed.Id, InvoiceId = invoice.Id, CurrencyCode = currency
                        });
                        log.Append("(late open) ");
                    }
                    break;
                case 9 when orders.Count > 1 && random.Next(2) == 0 && order.Status != OrderStatus.Cancelled:
                    if ((await Fixture.GetService<IInvoiceService>().CancelOrderAsync(order.Id, "c")).Success) kind = "cancel";
                    break;
                case 10 when before.Any(c => c.Status == GiftCardStatus.Suspended):
                    var chosen = before.Where(c => c.Status == GiftCardStatus.Suspended).OrderBy(_ => random.Next()).First();
                    kind = "activate";
                    touched = chosen.Id;
                    if (!(await cardsService.ActivateGiftCardAsync(chosen.Id, "sam")).Success) return log + "=> STAFF CANNOT ACTIVATE";
                    decided.Add(chosen.Id);
                    hasDecision = true;
                    break;
                case 11:
                    if ((await purchased.GetWaitingAsync(invoice.Id)) is { Count: > 0 } waitingNow)
                    {
                        var card = waitingNow
                            .OrderBy(w => orders.FindIndex(o => o.LineItems!.Any(l => l.Id == w.LineItemId)))
                            .ThenBy(w => w.Amount)
                            .ThenBy(w => w.IssuanceIndex)
                            .ElementAt(random.Next(waitingNow.Count));
                        kind = "issue";
                        var issue = new IssueWaitingGiftCardParameters { InvoiceId = invoice.Id, LineItemId = card.LineItemId, IssuanceIndex = card.IssuanceIndex, PerformedBy = "sam" };
                        if ((await purchased.IssueWaitingAsync(issue)).ResultObject is not { } made) return log + "=> STAFF CANNOT ISSUE";
                        if ((await purchased.IssueWaitingAsync(issue)).ResultObject != null) return log + "=> ISSUED TWICE";
                        decided.Add(made.Id);
                        hasDecision = true;
                    }
                    break;
                case 12 when before.Any(c => c.Status == GiftCardStatus.Active && c.CurrentBalance > 5m):
                    var spent = before.First(c => c.Status == GiftCardStatus.Active && c.CurrentBalance > 5m);
                    kind = "spend";
                    (await cardsService.AdjustBalanceAsync(new AdjustGiftCardBalanceParameters { GiftCardId = spent.Id, DeltaAmount = -Pick(5m, spent.CurrentBalance), Reason = "s" })).Success.ShouldBeTrue();
                    break;
                case 13 when order.Status is OrderStatus.ReadyToFulfill or OrderStatus.Processing or OrderStatus.Shipped:
                    var next = order.Status == OrderStatus.ReadyToFulfill ? OrderStatus.Processing : OrderStatus.ReadyToFulfill;
                    if ((await Fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = next, Reason = "r" })).Success) kind = "status";
                    break;
            }

            Fixture.DbContext.ChangeTracker.Clear();
            if (kind == "") continue;
            Seen(kind);
            if (kind == "cancel" && (await GetOrdersAsync(invoice)).All(o => o.Status == OrderStatus.Cancelled))
            {
                // The invoice is cancelled with its last order, and its cards with it, as before.
                Seen("invoice cancelled");
                return (await GetCardsAsync(invoice)).Any(IsUsable) ? log + "=> USABLE CARD OF A CANCELLED INVOICE" : null;
            }

            var isLost = kind == "back" && log.ToString().TrimEnd().EndsWith("(again)") ? log.ToString().LastIndexOf("dispute-lost") > log.ToString().LastIndexOf("refund") : kind == "back" && log.ToString().LastIndexOf("dispute-lost") > log.ToString().LastIndexOf("refund");
            log.Append(kind is "pay" or "back" or "open" or "won" ? "" : $"{kind}{ids.IndexOf(order.Id)} ");
            var back = pays.Sum(p => p.Back);
            if (back > backBefore)
            {
                // A decision of staff is about the money that was back then.
                decided.Clear();
            }

            if (await CheckAsync(invoice, total, pays, before, kind, touched, decided, hasDecision, back > backBefore, isLost) is { } problem)
            {
                return $"{log}=> {problem}";
            }
        }

        return null;
    }

    private static bool IsUsable(GiftCard c) => c.Status is GiftCardStatus.Active or GiftCardStatus.Depleted;

    private async Task<string?> CheckAsync(
        Invoice invoice, decimal total, List<Pay> pays, List<GiftCard> before, string kind, Guid? touched, HashSet<Guid> decided, bool hasDecision, bool isMoneyBack, bool isLost)
    {
        var after = await GetCardsAsync(invoice);
        var orders = await GetOrdersAsync(invoice);
        var notes = await GetNotesAsync(invoice);
        var paid = pays.Sum(p => p.Amount);
        var back = pays.Sum(p => p.Back);
        var kept = paid - back;
        var isOpen = pays.Any(p => p.IsOpen);
        var usable = after.Where(IsUsable).ToList();
        var lines = orders.SelectMany(o => o.LineItems!.Where(l => l.LineItemType == LineItemType.GiftCard).Select(l => (Order: o, Line: l))).ToList();
        string Name(GiftCard c) => $"{c.InitialBalance:0}/{c.Status}/bal{c.CurrentBalance:0}";
        string All() => $"cards [{string.Join(", ", after.Select(Name))}] kept {kept} of {paid}";

        // The ledger of the database must be the ledger of the test, or the rest proves nothing.
        await using (var db = Fixture.CreateDbContext())
        {
            var stored = db.Payments.Where(p => p.InvoiceId == invoice.Id && p.PaymentSuccess).Select(p => p.Amount).ToList().Sum();
            if (Math.Abs(stored - kept) > 0.01m) return $"MODEL: ledger {kept} but stored {stored}";
        }

        foreach (var (_, line) in lines)
        {
            if (after.Count(c => c.SourceLineItemId == line.Id) > line.Quantity) return "TOO MANY CARDS";
        }

        if (after.Count > 0 && paid < total) return "ISSUED BEFORE PAID";

        // 1. Never more to spend than the store kept, unless staff decided so for this money.
        if (usable.Where(c => !decided.Contains(c.Id)).Sum(c => c.InitialBalance) > kept && (decided.Count == 0 || kept <= 0m))
            return $"MORE USABLE THAN KEPT, {All()}";

        // 2. Money that went back takes effect at once.
        if (isMoneyBack && kept <= 0m && usable.Count > 0) return $"NOTHING KEPT BUT USABLE, {All()}";

        // 3. A card only stops working for a reason.
        var stopped = before.Where(IsUsable).Where(b => !IsUsable(after.Single(a => a.Id == b.Id))).ToList();
        foreach (var card in stopped)
        {
            var isCancelledOrder = lines.Single(l => l.Line.Id == card.SourceLineItemId).Order.Status == OrderStatus.Cancelled;
            var now = after.Single(a => a.Id == card.Id);
            Seen($"stopped-{kind}-{now.Status}");
            if (kind == "open") continue;
            if (kind is not ("back" or "cancel")) return $"STOPPED BY {kind}: {Name(now)}{(hasDecision ? " (staff decided something)" : "")}, {All()}";
            if (kind == "cancel" && !isCancelledOrder && hasDecision) { Seen("KNOWN: another order cancelled after a staff decision"); continue; }
            if (kind == "cancel" && !isCancelledOrder) return $"STOPPED BY CANCELLING ANOTHER ORDER: {Name(now)}{(hasDecision ? " (staff decided something)" : "")}, {All()}";
            if (kind == "cancel" && decided.Contains(card.Id)) return $"STAFF DECISION UNDONE: {Name(now)}";
            if (before.Where(IsUsable).Sum(c => c.InitialBalance) <= kept && !isCancelledOrder && isLost) { Seen("lost dispute, unclear although kept covers all"); continue; }
            if (before.Where(IsUsable).Sum(c => c.InitialBalance) <= kept && !isCancelledOrder) return $"STOPPED ALTHOUGH THE MONEY FOR ALL IS KEPT: {Name(now)}, {All()}";
            if (before.Where(IsUsable).Sum(c => c.InitialBalance) <= kept) Seen("stopped-of-cancelled-order-though-kept");
        }

        // 4. Staff can read about every card that stopped, and what was spent of it.
        foreach (var card in after.Where(c => !IsUsable(c)))
        {
            var mask = Fixture.GetService<IGiftCardService>().MaskCode(card.Code);
            if (!notes.Any(n => n.Contains(mask))) return $"NO NOTE about {Name(card)}";
            if (card.Status == GiftCardStatus.Suspended && card.CurrentBalance < card.InitialBalance && !notes.Any(n => n.Contains(mask) && n.Contains("already spent")))
                return $"NO NOTE of the spent amount, {Name(card)}";
        }

        if (notes.Any(n => after.Any(c => n.Contains(c.Code)))) return "FULL CODE IN A NOTE";

        // 5. Nothing went back and nothing is disputed: every card works, and every card of a released order exists.
        if (!isOpen && back <= 0m && paid >= total)
        {
            if (after.FirstOrDefault(c => !IsUsable(c)) is { } bad) return $"PAID BUT NOT USABLE: {Name(bad)}, {All()}";
            foreach (var (order, line) in lines.Where(l => l.Order.Status is not (OrderStatus.OnHold or OrderStatus.Cancelled)))
            {
                if (after.Count(c => c.SourceLineItemId == line.Id) != line.Quantity) return $"PAID BUT MISSING {line.Name}";
            }
        }

        // 6. A card that is not issued has a note.
        if (paid >= total && !isOpen)
        {
            foreach (var (order, line) in lines)
            {
                if (after.Count(c => c.SourceLineItemId == line.Id) < line.Quantity && !notes.Any(n => n.Contains($"\"{line.Name}\""))) return $"NO NOTE that {line.Name} is not issued";
            }

            var waiting = await Fixture.GetService<IPurchasedGiftCardService>().GetWaitingAsync(invoice.Id);
            if (waiting.Any(w => w.UnclearRefundAmount == null)) return $"READY BUT NOT ISSUED, {All()}";
            if (waiting.Count > 0) Seen("waiting");
        }

        return null;
    }
}
