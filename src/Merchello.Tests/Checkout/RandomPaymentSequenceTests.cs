using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Stripe;
using Xunit;
using Invoice = Merchello.Core.Accounting.Models.Invoice;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Pays one order from two browser tabs, with saved and new cards, while gateways lose answers, throttle, decline, ask for
/// 3D Secure and send their events late, twice or not at all, and staff refund and cancel. Both gateways keep a ledger of
/// their own. Afterwards that ledger and the shop must agree, whatever happened.
/// </summary>
[Collection("Integration Tests")]
public class RandomPaymentSequenceTests : IClassFixture<ServiceTestFixture>
{
    /// <summary>For a longer run: the first seed and how many, for example <c>1000,500</c>.</summary>
    private const string SeedsVariable = "MERCHELLO_PAYMENT_SEEDS";

    /// <summary>
    /// With <c>click</c> Stripe refuses everything during a click, or nothing. Otherwise each request has its own luck: also
    /// a repeat of the first one, and a lookup after it.
    /// </summary>
    private const string FaultsVariable = "MERCHELLO_PAYMENT_FAULTS";

    private const int Steps = 25;

    private readonly ServiceTestFixture _fixture;
    private readonly List<string> _log = [];
    private readonly HashSet<string> _warnedAbout = [];
    private readonly List<string> _chargesInOrder = [];
    private readonly HashSet<string> _checkedRecords = [];
    private readonly List<(string Alias, string Payload)> _events = [];
    private readonly List<(string Alias, string Payload)> _delivered = [];
    private readonly CheckoutTabTestDriver[] _tabs = [new("tab 1"), new("tab 2")];
    private Random _random = null!;
    private FakeStripeApi _stripe = null!;
    private FakeCardGateway _cards = null!;
    private CheckoutPaymentTestDriver _shopper = null!;
    private SavedCardTestDriver _savedCards = null!;
    private SavedPaymentMethod[] _savedMethods = [];
    private int _streets;

    public RandomPaymentSequenceTests(ServiceTestFixture fixture) => _fixture = fixture;

    public static TheoryData<int> Seeds()
    {
        var range = (Environment.GetEnvironmentVariable(SeedsVariable) ?? "1,25").Split(',').Select(int.Parse).ToArray();
        return new TheoryData<int>(Enumerable.Range(range[0], range[1]));
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task LedgerAndRecordsAgree(int seed)
    {
        _random = new Random(seed);
        try
        {
            await StartAsync();
            for (var step = 0; step < Steps; step++)
            {
                await TakeStepAsync();
                CheckDoubleCharges();
                await CheckNewRecordsAsync();
            }

            Log("--- everything arrives ---");
            await SettleAsync();
            CheckDoubleCharges();
            await CheckRecordsAsync();
            await CheckShopperCanPayAsync();
        }
        catch (Exception ex)
        {
            throw new ShouldAssertException($"Seed {seed}: {ex.Message}\n{string.Join('\n', _log)}", ex);
        }
    }

    private async Task StartAsync()
    {
        _stripe = new FakeStripeApi();
        _cards = new FakeCardGateway();
        _shopper = new CheckoutPaymentTestDriver(_fixture);
        _savedCards = new SavedCardTestDriver(_fixture, _shopper, await _stripe.CreateProviderAsync());
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(FakeCardGateway.Alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                _cards,
                new PaymentProviderSetting { ProviderAlias = FakeCardGateway.Alias, DisplayName = "Fake cards", IsEnabled = true }));
        _savedMethods = [await _savedCards.StartAsync(), await _savedCards.AddCardAsync()];
    }

    private Task TakeStepAsync() => Next(100) switch
    {
        < 34 => PayAsync(PickTab(), PickMethod()),
        < 40 => PayInBothTabsAsync(),
        < 50 => AnswerChallengeAsync(PickTab()),
        < 62 => DeliverEventAsync(),
        < 66 => SettlePendingAsync(),
        < 78 => PayAnotherWayAsync(PickTab()),
        < 82 => ReadHoldAsync(PickTab()),
        < 86 => ChangeAddressAsync(),
        < 89 => RefundInTheShopAsync(),
        < 94 => RefundInTheDashboardAsync(),
        < 97 => CancelInvoiceAsync(),
        _ => SettleByStaffAsync()
    };

    private CheckoutTabTestDriver PickTab() => _tabs[Next(2)];

    private int PickMethod() => Next(3);

    private async Task PayInBothTabsAsync()
    {
        var methods = (PickMethod(), PickMethod());
        await Task.WhenAll(
            Task.Run(() => PayAsync(_tabs[0], methods.Item1)),
            Task.Run(() => PayAsync(_tabs[1], methods.Item2)));
    }

    /// <summary>Clicks "Pay". Method 0 and 1 are saved cards, 2 is a new card.</summary>
    private async Task PayAsync(CheckoutTabTestDriver tab, int method, bool hasFaults = true)
    {
        if (tab.IsDone)
        {
            return;
        }

        var faults = SetFaults(hasFaults);
        var fingerprint = $"method {method}";
        ProcessPaymentResultDto answer;
        string key;
        if (method < 2)
        {
            key = tab.GetKey(fingerprint);
            tab.OnSent(fingerprint, key);
            answer = await _savedCards.PayAsync(_savedMethods[method], key, tab.InvoiceId != null && Flip() ? tab.InvoiceId : null);
        }
        else
        {
            var form = await _shopper.OpenPaymentFormAsync(FakeCardGateway.Alias);
            if (!form.Success || form.InvoiceId is not { } invoiceId)
            {
                Log($"{tab.Name}: no card form: {form.ErrorMessage}");
                return;
            }

            key = tab.GetKey(fingerprint);
            tab.OnSent(fingerprint, key);
            answer = (await _shopper.Orchestration.ProcessPaymentAsync(new ProcessPaymentDto
            {
                InvoiceId = invoiceId,
                ProviderAlias = FakeCardGateway.Alias,
                MethodAlias = "cards",
                PaymentMethodToken = $"tok_{Guid.NewGuid():N}",
                IdempotencyKey = key
            })).Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        }

        tab.OnAnswered(fingerprint, answer);
        if (answer is { Status: "requiresAction", TransactionId: { } intentId })
        {
            tab.Challenge = (fingerprint, key, intentId, answer.InvoiceId);
        }

        Log($"{tab.Name}: pay with {fingerprint}, key {Short(key)} [{faults}] -> {Describe(answer)}");
    }

    /// <summary>The shopper passes or fails 3D Secure. The bank then has the answer before the shop does.</summary>
    private async Task AnswerChallengeAsync(CheckoutTabTestDriver tab, bool isSure = false)
    {
        if (tab.Challenge is not { } challenge)
        {
            return;
        }

        tab.Challenge = null;
        var intent = _stripe.PaymentIntents.Single(p => Text(p, "id") == challenge.PaymentIntentId);
        var isPassed = isSure || Next(4) > 0;
        if (Text(intent, "status") == "requires_action")
        {
            _stripe.Settle(intent, isPassed ? "succeeded" : "requires_payment_method");
            CollectEvents();
            CheckDoubleCharges();
        }

        if (!isSure && Next(4) == 0)
        {
            await DeliverEventAsync();
        }

        var faults = SetFaults(!isSure);
        var method = int.Parse(challenge.Fingerprint[^1..], CultureInfo.InvariantCulture);
        tab.OnSent(challenge.Fingerprint, challenge.Key);
        var answer = await _savedCards.ConfirmAsync(_savedMethods[method], $"{challenge.Key}-3ds", challenge.InvoiceId, challenge.PaymentIntentId);
        tab.OnAnswered(challenge.Fingerprint, answer);
        if (answer is { Success: true, Status: "pending" })
        {
            var page = await _shopper.ReturnAsync(challenge.InvoiceId, challenge.PaymentIntentId);
            Log($"{tab.Name}: return page -> {(page.Success ? "ok" : "no")} {page.Message}");
        }

        Log($"{tab.Name}: 3D Secure for {challenge.PaymentIntentId} {(isPassed ? "passed" : "failed")} [{faults}] -> {Describe(answer)}");
    }

    /// <summary>Clicks "Pay another way" when it is offered, after having read that both payments could go through.</summary>
    private async Task PayAnotherWayAsync(CheckoutTabTestDriver tab)
    {
        await LetTimePassAsync();
        var hold = await _shopper.Holds.GetPaymentHoldAsync();
        if (!hold.CanPayAnotherWay)
        {
            return;
        }

        var known = _stripe.PaymentIntents.Select(p => Text(p, "id")).Concat(_cards.Ledger.Select(p => p.Id)).ToList();
        var left = await _shopper.Holds.ReleasePaymentHoldAsync();
        if (!left.IsHeld)
        {
            _warnedAbout.UnionWith(known);
            tab.KeepOnly(left.OpenPaymentKeys);
        }

        Log($"{tab.Name}: pay another way -> {left.Message ?? $"free, keys {string.Join(' ', (left.OpenPaymentKeys ?? []).Select(Short))}"}");
    }

    private async Task ReadHoldAsync(CheckoutTabTestDriver tab)
    {
        var hold = await _shopper.Holds.GetPaymentHoldAsync();
        tab.KeepOnly(hold.OpenPaymentKeys);
        Log($"{tab.Name}: reads the hold -> {hold.Message ?? "none"}");
    }

    private async Task ChangeAddressAsync()
    {
        if (_tabs.Any(t => t.IsDone) || !await _shopper.HasBasketAsync())
        {
            return; // Paid, perhaps by an event
        }

        await _shopper.SaveAddressAsync(street: $"{++_streets + 1} High Street");
        Log("the shopper changes the address");
    }

    private async Task DeliverEventAsync()
    {
        CollectEvents();
        var isRepeated = _events.Count == 0 || Next(5) == 0;
        var source = isRepeated ? _delivered : _events;
        if (source.Count > 0)
        {
            await DeliverAsync(source[Next(source.Count)]);
        }
    }

    private async Task DeliverAsync((string Alias, string Payload) message)
    {
        SetFaults(false);
        var security = new Mock<IWebhookSecurityService>();
        security
            .Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true); // The shop forgets events after a while, so a repeated one is worked on again
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(message.Payload));
        context.Request.Headers["Stripe-Signature"] = EventUtility.GenerateSignatureHeader(message.Payload, "whsec_fake");
        var controller = new PaymentWebhookController(
            _fixture.PaymentProviderManagerMock.Object,
            _shopper.Payments,
            _shopper.Invoices,
            security.Object,
            NullLogger<PaymentWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        var isAccepted = await controller.HandleWebhook(message.Alias, CancellationToken.None) is OkObjectResult or OkResult;
        _fixture.DbContext.ChangeTracker.Clear();
        if (isAccepted && _events.Remove(message))
        {
            _delivered.Add(message);
        }

        var news = JsonNode.Parse(message.Payload)!.AsObject();
        Log($"event {news["type"] ?? news["Status"]} for {news["data"]?["object"]?["id"] ?? news["Id"]} -> {(isAccepted ? "ok" : "sent again later")}");

        // An event says how things were when it was sent, so the refund after it may still be missing
        _checkedRecords.UnionWith((await LoadInvoicesAsync()).SelectMany(i => i.Payments!).Select(p => p.TransactionId!));
    }

    private Task SettlePendingAsync()
    {
        foreach (var intent in _stripe.PaymentIntents.Where(p => Text(p, "status") == "processing").ToList())
        {
            _stripe.Settle(intent, Flip() ? "succeeded" : "requires_payment_method");
            Log($"the bank ends {Text(intent, "id")}: {Text(intent, "status")}");
        }

        foreach (var payment in _cards.Ledger.Where(p => p.Status == "pending"))
        {
            _cards.Settle(payment, Flip() ? "paid" : "declined");
            Log($"the bank ends {payment.Id}: {payment.Status}");
        }

        CollectEvents();
        return Task.CompletedTask;
    }

    private async Task RefundInTheShopAsync()
    {
        var recorded = (await LoadInvoicesAsync())
            .SelectMany(i => i.Payments!)
            .Where(p => p is { PaymentType: PaymentType.Payment, PaymentSuccess: true })
            .ToList();
        if (recorded.Count == 0)
        {
            return;
        }

        SetFaults(false);
        var payment = recorded[Next(recorded.Count)];
        var amount = Flip() ? (decimal?)null : 30m;
        var result = await _shopper.Payments.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = amount,
            Reason = "Staff"
        });
        _fixture.DbContext.ChangeTracker.Clear();
        Log($"staff refund {amount?.ToString(CultureInfo.InvariantCulture) ?? "all"} of {payment.TransactionId} -> {(result.Success ? "ok" : result.Messages.FirstOrDefault()?.Message)}");
    }

    private Task RefundInTheDashboardAsync()
    {
        var paid = _stripe.Charges.Where(c => GetNet(c) > 0m).ToList();
        if (paid.Count > 0)
        {
            var charge = paid[Next(paid.Count)];
            var amount = Flip() ? GetNet(charge) : Math.Min(20m, GetNet(charge));
            _stripe.Refund(charge, (long)(amount * 100m));
            Log($"staff refund {amount} of {Text(charge, "id")} in the Stripe dashboard");
        }

        return Task.CompletedTask;
    }

    private async Task CancelInvoiceAsync()
    {
        var open = (await LoadInvoicesAsync()).Where(i => !i.IsCancelled && i.Payments!.Count == 0).ToList();
        if (open.Count > 0)
        {
            await CancelAsync(open[Next(open.Count)], "staff cancel an invoice");
        }
    }

    private async Task CancelAsync(Invoice invoice, string why)
    {
        var result = await _shopper.Invoices.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Reason = "Staff",
            AuthorName = "Staff"
        });
        _fixture.DbContext.ChangeTracker.Clear();
        Log($"{why} ({Short(invoice.Id.ToString("N"))}) -> {(result.Success ? "ok" : result.Messages.FirstOrDefault()?.Message)}");
    }

    /// <summary>Staff do what the note on the invoice asks: look the payment up, then record it or cancel the invoice.</summary>
    private async Task SettleByStaffAsync()
    {
        if ((await _shopper.Holds.GetPaymentHoldAsync()).MessageKey != "checkout.paymentNeedsCheck")
        {
            return;
        }

        foreach (var open in _stripe.PaymentIntents.Where(p => Text(p, "status") is "processing" or "requires_action"))
        {
            _stripe.Settle(open, "canceled");
        }

        CollectEvents();
        var news = _events.Where(e => e.Alias == SavedCardTestDriver.ProviderAlias).ToList();
        Log($"staff check Stripe and have {news.Count} events sent again");
        foreach (var message in news)
        {
            await DeliverAsync(message);
        }

        if ((await _shopper.Holds.GetPaymentHoldAsync()).MessageKey == "checkout.paymentNeedsCheck")
        {
            foreach (var invoice in (await LoadInvoicesAsync()).Where(i => !i.IsCancelled && i.Payments!.Count == 0))
            {
                await CancelAsync(invoice, "staff find no payment and cancel the invoice");
            }
        }
    }

    /// <summary>Every payment ends and every event arrives, some of them twice.</summary>
    private async Task SettleAsync()
    {
        SetFaults(false);
        await SettlePendingAsync();
        for (var round = 0; round < 4 && _events.Count > 0; round++)
        {
            foreach (var message in _events.OrderBy(_ => Next(1000)).ToList())
            {
                await DeliverAsync(message);
            }

            CollectEvents();
        }

        foreach (var message in _delivered.Where(_ => Flip()).ToList())
        {
            await DeliverAsync(message);
        }
    }

    /// <summary>
    /// Of two payments that both kept their money when the second was charged, the shopper must have been warned about one.
    /// </summary>
    private void CheckDoubleCharges()
    {
        CollectEvents();
        var charged = _stripe.Charges.Select(c => (Id: Text(c, "id"), Net: GetNet(c)))
            .Concat(_cards.Ledger.Where(p => p.Status == "paid").Select(p => (p.Id, Net: p.Amount - p.Refunded)))
            .ToList();
        foreach (var (id, _) in charged.Where(c => !_chargesInOrder.Contains(c.Id)))
        {
            var unexpected = _chargesInOrder.Where(first =>
                charged.Single(c => c.Id == first).Net > 0m &&
                !_warnedAbout.Contains(first) &&
                !_warnedAbout.Contains(id)).ToList();
            unexpected.ShouldBeEmpty($"{id} was charged although the shopper had paid already, and nobody warned them");
            _chargesInOrder.Add(id);
        }
    }

    /// <summary>
    /// A payment that was recorded because a shopper was waiting must be recorded as it is now: the gateway can repeat an
    /// answer from before a refund.
    /// </summary>
    private async Task CheckNewRecordsAsync()
    {
        var payments = (await LoadInvoicesAsync()).SelectMany(i => i.Payments!).Where(p => p.PaymentSuccess).ToList();
        var ledger = GetLedger();
        foreach (var payment in payments.Where(p => p.PaymentType == PaymentType.Payment && _checkedRecords.Add(p.TransactionId!)))
        {
            GetNet(payment, payments).ShouldBe(ledger[payment.TransactionId!].Net, $"{payment.TransactionId} was recorded, but less of it is left");
        }
    }

    private Dictionary<string, (string Id, decimal Amount, decimal Net)> GetLedger() =>
        _stripe.Charges.Select(c => (Id: Text(c, "id"), Amount: 100m, Net: GetNet(c)))
            .Concat(_cards.Ledger.Where(p => p.Status == "paid").Select(p => (p.Id, p.Amount, Net: p.Amount - p.Refunded)))
            .ToDictionary(c => c.Id);

    private async Task CheckRecordsAsync()
    {
        var payments = (await LoadInvoicesAsync()).SelectMany(i => i.Payments!).Where(p => p.PaymentSuccess).ToList();
        var ledger = GetLedger();
        var received = payments.Where(p => p.PaymentType == PaymentType.Payment).ToList();
        foreach (var payment in received)
        {
            ledger.ShouldContainKey(payment.TransactionId!, "a payment was recorded that the gateway did not take");
        }

        foreach (var charge in ledger.Values)
        {
            var recorded = received.Where(p => p.TransactionId == charge.Id).ToList();
            if (recorded.Count == 0)
            {
                charge.Net.ShouldBe(0m, $"{charge.Id} was charged and is not recorded");
                continue;
            }

            var payment = recorded.ShouldHaveSingleItem($"{charge.Id} is recorded more than once");
            payment.Amount.ShouldBe(charge.Amount);
            GetNet(payment, payments).ShouldBe(charge.Net, $"{charge.Id}: what is left of it differs");
        }
    }

    /// <summary>When no money was kept, the shopper gets an order in the end, without help from a developer.</summary>
    private async Task CheckShopperCanPayAsync()
    {
        if (_chargesInOrder.Count > 0 || _tabs.Any(t => t.IsDone))
        {
            return;
        }

        var tab = PickTab();
        var method = PickMethod();
        Log($"--- {tab.Name} is not charged yet and pays with method {method} ---");
        for (var click = 0; click < 6 && _chargesInOrder.Count == 0; click++)
        {
            await PayAsync(tab, method, hasFaults: false);
            CheckDoubleCharges();
            if (_chargesInOrder.Count == 0)
            {
                // Who has paid does not go on with an older 3D Secure window, which they were warned about
                await AnswerChallengeAsync(tab, isSure: true);
            }

            await SettleByStaffAsync();
            CheckDoubleCharges();
            await PayAnotherWayAsync(tab);
        }

        _chargesInOrder.Count.ShouldBe(1, "a shopper who was never charged cannot pay");
        await CheckRecordsAsync();
    }

    private string SetFaults(bool hasFaults)
    {
        var isPerClick = Environment.GetEnvironmentVariable(FaultsVariable) == "click";
        if (!isPerClick)
        {
            _stripe.OnRequest = () =>
            {
                var fault = hasFaults ? Next(100) : 99;
                _stripe.LosesAnswers = fault < 15;
                _stripe.Refusal = fault is >= 15 and < 27 ? (System.Net.HttpStatusCode.TooManyRequests, "rate_limit_error") : null;
            };
        }

        var kind = hasFaults ? Next(10) : 9;
        _stripe.TimesOutAtTheProxy = _cards.LosesAnswers = kind is 0 or 1 or 2;
        _stripe.HidesObjects = kind is 1 or 3;
        _cards.Throttles = kind == 4;
        if (isPerClick)
        {
            _stripe.Refusal = kind == 4 ? (Flip() ? System.Net.HttpStatusCode.TooManyRequests : System.Net.HttpStatusCode.Unauthorized, "invalid_request_error") : null;
        }

        var status = hasFaults ? Next(8) : 7;
        _stripe.NextStatus = status switch { 0 or 1 => "declined", 2 => "processing", 3 or 4 => "requires_action", _ => "succeeded" };
        _cards.NextStatus = status switch { 0 or 1 => "declined", 2 => "pending", _ => "paid" };
        return string.Join(", ", new[]
        {
            _stripe.TimesOutAtTheProxy ? "answer lost" : null,
            _stripe.HidesObjects ? "cannot be looked up" : null,
            _cards.Throttles ? "throttled" : null,
            $"new payments: {_stripe.NextStatus}"
        }.OfType<string>());
    }

    private void CollectEvents()
    {
        lock (_events)
        {
            _events.AddRange(_stripe.Events.Select(e => (SavedCardTestDriver.ProviderAlias, e.ToJsonString())));
            _stripe.Events.Clear();
            _events.AddRange(_cards.Events.Select(e => (FakeCardGateway.Alias, e)));
            _cards.Events.Clear();
        }
    }

    private async Task LetTimePassAsync()
    {
        await using var db = _fixture.CreateDbContext();
        foreach (var invoice in await db.Invoices.ToListAsync())
        {
            if (invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc))
            {
                invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] =
                    DateTime.UtcNow.AddMinutes(-20).ToString("O", CultureInfo.InvariantCulture);
            }
        }

        await db.SaveChangesAsync();
    }

    private async Task<List<Invoice>> LoadInvoicesAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Payments).Where(i => !i.IsDeleted).ToListAsync();
    }

    private int Next(int limit)
    {
        lock (_random)
        {
            return _random.Next(limit);
        }
    }

    private bool Flip() => Next(2) == 0;

    private void Log(string line)
    {
        lock (_log)
        {
            _log.Add(line);
        }
    }

    private static decimal GetNet(Payment payment, List<Payment> payments) =>
        payment.Amount - payments.Where(p => p.ParentPaymentId == payment.Id).Sum(p => Math.Abs(p.Amount));

    private static decimal GetNet(JsonObject intent) =>
        (intent["amount"]!.GetValue<long>() - (intent["latest_charge"]?["amount_refunded"]?.GetValue<long>() ?? 0L)) / 100m;

    private static string Text(JsonObject source, string name) => source[name]!.GetValue<string>();

    private static string Short(string id) => id.Length > 10 ? id[..10] : id;

    private static string Describe(ProcessPaymentResultDto answer) =>
        $"{(answer.Success ? "ok" : "no")} {answer.Status} {answer.TransactionId}{(answer.IsPaymentAttemptOver ? " over" : string.Empty)} on {Short(answer.InvoiceId.ToString("N"))} {answer.ErrorMessage}";
}
