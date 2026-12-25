using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// Random journeys of an invoice with gift cards, checked after every step against a simple money model. Set
/// MERCHELLO_JOURNEY_SEEDS to another range, such as <c>480-1100</c>, to run other journeys.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardJourneyTests(ServiceTestFixture fixture, ITestOutputHelper output) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    public static IEnumerable<object[]> Blocks => Enumerable.Range(0, 16).Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Blocks))]
    public async Task Journeys(int block)
    {
        var failures = new List<string>();
        var (first, last) = GetSeeds();
        for (var seed = first + block; seed <= last; seed += 16)
        {
            failures.AddRange(await RunAsync(seed));
        }

        output.WriteLine(string.Join(", ", _seen.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value}")));
        failures.ShouldBeEmpty($"{failures.Count}\n" + string.Join("\n\n", failures.Take(6)));
    }

    // 186 and 438 once failed: a card that waited for a lost dispute, and a card of a cancelled order.
    private static (int First, int Last) GetSeeds() =>
        Environment.GetEnvironmentVariable("MERCHELLO_JOURNEY_SEEDS")?.Split('-') is [var first, var last]
            ? (int.Parse(first), int.Parse(last))
            : (180, 440);

    private readonly Dictionary<string, int> _seen = [];

    private void Count(string what, int by = 1) => _seen[what] = _seen.GetValueOrDefault(what) + by;

    private async Task<List<string>> RunAsync(int seed)
    {
        var random = new Random(seed);
        var log = new StringBuilder($"seed {seed}: ");
        var failures = new List<string>();
        var builder = Fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var option = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var orderCount = random.Next(1, 3);
        var discountPercentage = random.Next(3) == 0 ? 10m : 0m;
        var goods = 0m;
        var isRounded = seed % 4 == 0;
        var face = isRounded ? 5000.37m : 50m;
        var scale = isRounded ? 100m : 1m;
        var provider = isRounded ? "paypal" : "stripe";
        decimal Charge(decimal amount) => isRounded ? Math.Round(amount, 0, MidpointRounding.AwayFromZero) : amount;
        var tolerance = 0m;
        var plan = new List<(int Cards, decimal Jacket)>();
        for (var i = 0; i < orderCount; i++)
        {
            plan.Add((i == 0 ? random.Next(1, 4) : random.Next(0, 3), random.Next(2) == 0 ? 0m : new[] { 30m, 50m, 100m, 170m }[random.Next(4)] * scale));
            goods += plan[i].Cards * face + plan[i].Jacket;
        }

        var discount = goods * discountPercentage / 100m;
        var invoice = builder.CreateInvoice(total: goods - discount, customer: builder.CreateCustomer($"g{seed}@example.com"));
        if (isRounded)
        {
            invoice.CurrencyCode = "HUF";
            invoice.StoreCurrencyCode = "GBP";
        }

        invoice.SubTotal = goods;
        invoice.Discount = discount;
        invoice.AdjustedSubTotal = goods - discount;
        var orderIds = new List<Guid>();
        foreach (var (cards, jacket) in plan)
        {
            var order = builder.CreateOrder(invoice, warehouse, option, OrderStatus.ReadyToFulfill);
            orderIds.Add(order.Id);
            if (cards > 0)
            {
                builder.CreateLineItem(order, null, name: "Gift card", quantity: cards, amount: face, taxRate: 0m).LineItemType = LineItemType.GiftCard;
            }

            if (jacket > 0m)
            {
                builder.CreateLineItem(order, null, name: "Jacket", quantity: 1, amount: jacket, taxRate: 0m);
            }

            if (orderIds.Count == 1 && discount > 0m)
            {
                builder.CreateLineItem(order, null, name: "Discount", amount: -discount, isTaxable: false, taxRate: 0m, lineItemType: LineItemType.Discount);
            }
        }

        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        log.Append($"[{string.Join(" | ", plan.Select(p => $"{p.Cards}x50+{p.Jacket}"))} -{discountPercentage}%] ");

        var price = face * (100m - discountPercentage) / 100m;
        var open = new HashSet<string>();
        var closed = new HashSet<string>();
        var byStaff = new HashSet<Guid>();
        var paymentNumber = 0;
        for (var step = 0; step < 30; step++)
        {
            var orders = await GetOrdersAsync(invoice);
            List<Payment> payments;
            await using (var db = Fixture.CreateDbContext())
            {
                payments = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id && p.PaymentSuccess).ToListAsync();
            }

            var captured = payments.Where(p => p.PaymentType == PaymentType.Payment).ToList();
            var paid = captured.Sum(p => p.Amount);
            var orderNow = orders[random.Next(orders.Count)];
            switch (random.Next(10))
            {
                case 0 or 1 when orderNow.Status is OrderStatus.Pending or OrderStatus.ReadyToFulfill:
                    var held = await Fixture.GetService<IOrderHoldService>().PlaceAsync(new PlaceOrderHoldParameters { OrderId = orderNow.Id, Reason = "?" });
                    log.Append($"hold{orderIds.IndexOf(orderNow.Id)}{(held.Success ? "" : "!")}; ");
                    break;
                case 2 or 3 or 4 when orderNow.Status == OrderStatus.OnHold:
                    var hold = (await Fixture.GetService<IOrderHoldService>().GetHoldsAsync(invoice.Id)).FirstOrDefault(h => h.OrderId == orderNow.Id);
                    if (hold != null)
                    {
                        var released = await Fixture.GetService<IOrderHoldService>().ReleaseAsync(new ReleaseOrderHoldParameters
                        {
                            OrderId = orderNow.Id, HoldVersion = hold.Version, AcknowledgedWarnings = hold.Warnings, Reason = "ok"
                        });
                        log.Append($"release{orderIds.IndexOf(orderNow.Id)}{(released.Success ? "" : "!")}; ");
                    }

                    break;
                case 0 or 1 or 2 or 3 or 4 or 5 when paid < invoice.Total - tolerance && step > 1:
                    var amount = Charge(random.Next(3) == 0 && invoice.Total - paid > 25m * scale ? 25m * scale : invoice.Total - paid);
                    tolerance += isRounded ? 1m : 0m;
                    await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
                    {
                        InvoiceId = invoice.Id, ProviderAlias = provider, CurrencyCode = isRounded ? "HUF" : "GBP", TransactionId = $"pi_{seed}_{paymentNumber++}_{invoice.Id:N}", Amount = amount
                    });
                    log.Append($"pay {amount:0.##}; ");
                    break;
                case 6 or 7 when captured.Count > 0:
                    var parent = captured[random.Next(captured.Count)];
                    var left = parent.Amount - payments.Where(p => p.ParentPaymentId == parent.Id).Sum(p => Math.Abs(p.Amount));
                    var wanted = Charge(new[] { left, price, 30m * scale, 2 * price, 10m * scale, 50m * scale, 100m * scale }[random.Next(7)]);
                    if (left > 0m)
                    {
                        var refunded = await Fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters
                        {
                            PaymentId = parent.Id, Amount = Math.Min(left, wanted), Reason = "r"
                        });
                        log.Append($"refund {Math.Min(left, wanted):0.##}{(refunded.Success ? "" : "!")}; ");
                    }

                    break;
                case 8 when captured.Count > 0:
                    var disputed = captured[random.Next(captured.Count)].TransactionId!;
                    if (closed.Contains(disputed))
                    {
                        break;
                    }

                    var outcome = open.Contains(disputed) ? new[] { "won", "won", "lost", "closed" }[random.Next(4)] : null;
                    await Fixture.GetService<IPaymentService>().RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
                    {
                        ProviderAlias = provider, DisputeId = $"dp_{disputed}", OriginalTransactionId = disputed, InvoiceId = invoice.Id,
                        IsResolved = outcome != null, Outcome = outcome, CurrencyCode = isRounded ? "HUF" : "GBP"
                    });
                    log.Append($"dispute p{captured.FindIndex(p => p.TransactionId == disputed)} {outcome ?? "open"}; ");
                    (outcome == null ? open : closed).Add(disputed);
                    if (outcome != null)
                    {
                        open.Remove(disputed);
                    }

                    break;
                case 9 when random.Next(3) == 0 && orders.Count > 1 && orderNow.Status != OrderStatus.Cancelled:
                    var cancelled = await Fixture.GetService<IInvoiceService>().CancelOrderAsync(orderNow.Id, "c");
                    log.Append($"cancel{orderIds.IndexOf(orderNow.Id)}{(cancelled.Success ? "" : "!")}; ");
                    break;
                case 9:
                    var service = Fixture.GetService<IPurchasedGiftCardService>();
                    var waitingNow = await service.GetWaitingAsync(invoice.Id);
                    if (waitingNow.Count > 0)
                    {
                        var choice = waitingNow[random.Next(waitingNow.Count)];
                        var parameters = new IssueWaitingGiftCardParameters
                        {
                            InvoiceId = invoice.Id, LineItemId = choice.LineItemId, IssuanceIndex = choice.IssuanceIndex, PerformedBy = "sam"
                        };
                        var issued = await service.IssueWaitingAsync(parameters);
                        if (issued.ResultObject == null)
                        {
                            failures.Add(log + " STAFF CANNOT ISSUE a card that waits");
                        }
                        else
                        {
                            byStaff.Add(issued.ResultObject.Id);
                            Count(choice.UnclearRefundAmount == null ? "staffReady" : "staffUnclear");
                            (await service.IssueWaitingAsync(parameters)).ResultObject.ShouldBeNull();
                        }

                        log.Append("staff issue; ");
                    }

                    break;
            }

            Fixture.DbContext.ChangeTracker.Clear();
            if (await CheckAsync(invoice, price, byStaff, tolerance) is { } problem)
            {
                failures.Add(log + " => " + problem);
                return failures;
            }
        }

        return failures;
    }

    private async Task<string?> CheckAsync(Invoice invoice, decimal price, HashSet<Guid> byStaff, decimal tolerance)
    {
        var orders = await GetOrdersAsync(invoice);
        var cards = await GetCardsAsync(invoice);
        await using var db = Fixture.CreateDbContext();
        var payments = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id && p.PaymentSuccess).ToListAsync();
        var current = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        var paid = payments.Where(p => p.PaymentType == PaymentType.Payment).Sum(p => p.Amount);
        var back = payments.Where(p => p.PaymentType != PaymentType.Payment).Sum(p => Math.Abs(p.Amount));
        var net = paid - back;
        var usable = cards.Where(c => c.Status is GiftCardStatus.Active or GiftCardStatus.Depleted).ToList();
        var lines = orders.SelectMany(o => o.LineItems!.Where(l => l.LineItemType == LineItemType.GiftCard).Select(l => (Order: o, Line: l))).ToList();
        foreach (var (_, line) in lines)
        {
            var ofLine = cards.Where(c => c.SourceLineItemId == line.Id).ToList();
            if (ofLine.Count > line.Quantity || ofLine.Select(c => c.IssuanceIndex).Distinct().Count() != ofLine.Count)
            {
                return "TOO MANY CARDS";
            }
        }

        if (cards.Count > 0 && paid < invoice.Total - tolerance)
        {
            return "ISSUED BEFORE PAID";
        }

        // Staff may give away a card for which the money was refunded. Without them the usable cards are paid for.
        if (byStaff.Count == 0 && usable.Count * price > net + 0.01m + tolerance)
        {
            return $"USABLE {usable.Count} x {price} BUT ONLY {net} IS PAID (total {invoice.Total}, back {back})";
        }

        if (paid < invoice.Total - tolerance || current.IsCancelled || payments.Any(p => p.IsDisputed))
        {
            return null;
        }

        var waiting = await Fixture.GetService<IPurchasedGiftCardService>().GetWaitingAsync(invoice.Id);
        var notes = await GetNotesAsync(invoice);
        var open = lines.Where(x => x.Order.Status is not (OrderStatus.OnHold or OrderStatus.Cancelled)).ToList();
        var gone = 0;
        foreach (var (_, line) in open)
        {
            var missing = line.Quantity - cards.Count(c => c.SourceLineItemId == line.Id);
            gone += missing - waiting.Count(w => w.LineItemId == line.Id);
        }

        Count("checked");
        Count("usable", usable.Count);
        Count("refused", gone);
        Count("unclear", waiting.Count(w => w.UnclearRefundAmount != null));
        Count("takenBack", cards.Count - usable.Count);
        var ready = waiting.Count(w => w.UnclearRefundAmount == null);
        if (ready > 0 && !notes.Any(n => n.Contains("press \"Issue gift card\"")))
        {
            return $"{ready} READY BUT NOT ISSUED, NO NOTE";
        }

        if (waiting.Any(w => w.UnclearRefundAmount != null) && !notes.Any(n => n.Contains("not clear") || n.Contains("disputed") || n.Contains("was refunded")))
        {
            return "UNCLEAR, NO NOTE";
        }

        var activeGift = lines.Where(x => x.Order.Status != OrderStatus.Cancelled).Sum(x => x.Line.Quantity) * price;
        var mustBeForCards = Math.Ceiling(Math.Max(0m, invoice.Total - net + tolerance - (invoice.Total - activeGift)) / price);
        if (gone > mustBeForCards)
        {
            return $"{gone} REFUSED, but at most {mustBeForCards} must have been refunded; paid {paid} back {back}";
        }

        // A later refund or a lost dispute can refuse a card that already had a note. Then that note stays.
        if (gone > 0 && !notes.Any(n => n.Contains("Gift card \"")))
        {
            return "REFUSED, NO NOTE: " + string.Join(" | ", notes);
        }

        return null;
    }
}
