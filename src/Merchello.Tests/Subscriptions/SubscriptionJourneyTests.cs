using System.Globalization;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Payments.Models;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// Random lives of a subscription next to a simple model of the payment provider. Whatever happens in between, an order holds
/// what was paid for, or waits for staff when that cannot be known.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionJourneyTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    private const int StepsPerJourney = 16;

    // More for a thorough check: set MERCHELLO_JOURNEYS
    private static readonly int Journeys =
        int.TryParse(Environment.GetEnvironmentVariable("MERCHELLO_JOURNEYS"), out var journeys) ? journeys : 25;

    public enum Gateway
    {
        Stripe,
        Braintree,
        PayPal
    }

    [Theory]
    [InlineData(Gateway.Stripe, true)]
    [InlineData(Gateway.Stripe, false)]
    [InlineData(Gateway.Braintree, true)]
    [InlineData(Gateway.Braintree, false)]
    [InlineData(Gateway.PayPal, true)]
    [InlineData(Gateway.PayPal, false)]
    public async Task EveryOrder_HoldsWhatWasPaidFor(Gateway gateway, bool hasDelivery)
    {
        var problems = new List<string>();
        var counts = new SortedDictionary<string, int>();
        for (var seed = 1; seed <= Journeys; seed++)
        {
            fixture.ResetDatabase();
            fixture.ResetMocks();
            fixture.TaxProviderManagerMock
                .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
            var journey = new Journey(fixture, gateway, hasDelivery, new Random((seed * 100) + (int)gateway), counts);
            await journey.RunAsync();
            problems.AddRange(journey.Problems.Select(problem => $"{seed}: {problem}\n   {string.Join("; ", journey.Log)}"));
        }

        output.WriteLine($"{gateway}, delivery {hasDelivery}, {Journeys} journeys: {string.Join(", ", counts.Select(c => $"{c.Key} {c.Value}"))}");
        problems.Count.ShouldBe(0, $"{problems.Count} problems\n" + string.Join("\n", problems.OrderBy(p => p.Length).Take(6)));
    }

    /// <summary>What a renewal is for. The country is where it goes.</summary>
    private sealed record Terms(int Quantity, string Country, decimal Amount);

    private sealed record Bill(string Id, Terms Terms, decimal Paid, DateTime At);

    /// <summary>A link of PayPal. Without a country, it is for the address of the day on which it is approved.</summary>
    private sealed record Link(string? Plan, int Quantity, decimal Amount, string? Country);

    private sealed class Journey
    {
        private readonly ServiceTestFixture _fixture;
        private readonly Gateway _gateway;
        private readonly bool _hasDelivery;
        private readonly Random _random;
        private readonly SortedDictionary<string, int> _counts;
        private readonly SubscriptionRenewalTestHost _site;
        private readonly List<Link> _links = [];
        private readonly List<(Terms Terms, DateTime Until)> _earlier = [];
        private readonly List<Terms> _unclear = [];
        private List<Bill> _bills = [];
        private List<Bill> _delivered = [];
        private Subscription _subscription = null!;
        private Terms _billed = null!; // What the provider charges for
        private decimal _unitPrice = 10m;
        private decimal _discount = 1m;
        private bool _isPaused;
        private DateTime? _skippedUntil;
        private DateTime? _skippedAt;
        private int _heldSkips;
        private bool _isShownPriceUnknown;
        private bool _losesAnswers;
        private int _plans;
        private Link? _newLink;

        public Journey(ServiceTestFixture fixture, Gateway gateway, bool hasDelivery, Random random, SortedDictionary<string, int> counts)
        {
            (_fixture, _gateway, _hasDelivery, _random, _counts) = (fixture, gateway, hasDelivery, random, counts);
            _site = new SubscriptionRenewalTestHost(fixture)
            {
                Capabilities = new SubscriptionProviderCapabilities
                {
                    SupportsSubscriptions = true,
                    SupportsQuantityChange = true,
                    SupportsRenewalShipping = true,
                    SupportsPause = gateway != Gateway.Braintree,
                    SupportsSkipNextBilling = gateway == Gateway.Stripe,
                    ReportsRenewalTotal = gateway == Gateway.Braintree
                },
                OnUpdateAmount = request => Change(request.ProviderSubscriptionId, request.Quantity, request.RenewalTotal, $"P-{++_plans}"),
                OnUpdateQuantity = (id, quantity, unitPrice) => Change(id, quantity, unitPrice * quantity, plan: null),
                OnLookUp = id => new ProviderSubscriptionResult
                {
                    Success = true, ProviderSubscriptionId = id, RenewalTotal = gateway == Gateway.Braintree ? _billed.Amount : null
                }
            };
        }

        public List<string> Problems { get; } = [];

        public List<string> Log { get; } = [];

        public async Task RunAsync()
        {
            var quantity = _random.Next(1, 4);
            _billed = new Terms(quantity, "GB", (quantity * 10m) + (_hasDelivery ? 4m : 0m));
            _subscription = await _site.SubscribeAsync(await _site.CreateOrderAsync(
                price: 10m, deliveryCost: 4m, quantity: quantity, hasFreeRenewalShipping: !_hasDelivery));
            await _site.SetDeliveryCostAsync("FR", 14m);
            for (var step = 0; step < StepsPerJourney && Problems.Count == 0; step++)
            {
                await StepAsync(step);
                while (_bills.Count > 0 && _random.Next(3) == 0)
                {
                    await DeliverNextAsync();
                }

                await CheckShownAsync();
            }

            while (_bills.Count > 0 && Problems.Count == 0)
            {
                await DeliverNextAsync();
            }

            await using var db = _fixture.CreateDbContext();
            var renewals = await db.SubscriptionInvoices.CountAsync() - 1;
            if (renewals != _delivered.Count + _heldSkips)
            {
                Problems.Add($"{renewals} renewals for {_delivered.Count} payments");
            }
        }

        private Task StepAsync(int step) => _random.Next(16) switch
        {
            0 or 1 or 2 => ChangeQuantityAsync(),
            3 or 4 => MoveAsync(),
            5 => ChangeDeliveryRateAsync(),
            6 or 7 or 8 => BillAsync(step),
            9 => PassAsync(_random.Next(1, 25)),
            10 or 11 => ApproveAsync(),
            12 => PauseOrResumeAsync(),
            13 => SkipAsync(),
            14 => ChangeDiscountAsync(),
            _ => ReportByWebhookAsync()
        };

        private ProviderSubscriptionResult Change(string id, int quantity, decimal amount, string? plan)
        {
            if (_gateway == Gateway.PayPal)
            {
                if (_losesAnswers)
                {
                    return ProviderSubscriptionResult.Unknown("No answer.");
                }

                _links.Add(_newLink = new Link(plan, quantity, amount, Country: null));
                return ProviderSubscriptionResult.Succeeded(id, providerPlanId: plan, approvalRedirectUrl: "https://www.paypal.com/approve");
            }

            if (!_losesAnswers || _random.Next(2) == 0)
            {
                SetBilled(_billed with { Quantity = quantity, Amount = amount });
            }

            return _losesAnswers ? ProviderSubscriptionResult.Unknown("No answer.") : ProviderSubscriptionResult.Succeeded(id);
        }

        private void SetBilled(Terms terms)
        {
            if (terms != _billed)
            {
                _earlier.Add((_billed, DateTime.UtcNow));
                _billed = terms;
            }
        }

        private async Task ChangeQuantityAsync()
        {
            var quantity = _random.Next(1, 4);
            await AskAsync($"quantity {quantity}", country: null, quantity, async () =>
                await _site.Subscriptions.UpdateQuantityAsync(
                    new UpdateSubscriptionQuantityParameters { SubscriptionId = _subscription.Id, Quantity = quantity }));
        }

        private async Task MoveAsync()
        {
            var saved = await LoadAsync();
            var current = saved.ShippingAddress?.CountryCode ?? "GB";
            var country = _random.Next(3) switch { 0 => "GB", 1 => "FR", _ => current };
            var address = SubscriptionRenewalTestHost.Address(country, $"{_random.Next(99)} Street");
            await AskAsync($"move to {country}", country, saved.Quantity, async () =>
            {
                var updates = _site.AmountUpdates.Count;
                var result = await _site.MoveAsync(_subscription, address);
                if (result.RequiredConfirmation is not { } question)
                {
                    return result;
                }

                Count("questions");
                if (_site.AmountUpdates.Count != updates)
                {
                    Problems.Add("The provider was told before the customer agreed");
                }

                return await _site.MoveAsync(_subscription, address, question.NewRenewalTotal);
            });
        }

        private async Task AskAsync(string what, string? country, int quantity, Func<Task<SubscriptionRenewalChangeResult>> ask)
        {
            var requests = _site.AmountUpdates.Count + _site.QuantityUpdates.Count;
            var before = _billed;
            _newLink = null;
            _losesAnswers = _random.Next(6) == 0;
            var result = await ask();
            var isAsked = _site.AmountUpdates.Count + _site.QuantityUpdates.Count > requests;
            Log.Add($"{what}{(isAsked && _losesAnswers ? " (no answer)" : string.Empty)}");
            if (isAsked && _losesAnswers)
            {
                Count("lost answers");
                if (result.Success)
                {
                    Problems.Add("A lost answer was a success");
                }

                var total = _site.AmountUpdates.Count > 0 && _hasDelivery ? _site.AmountUpdates[^1].RenewalTotal : quantity * _unitPrice;
                _unclear.Add(new Terms(quantity, country ?? _billed.Country, total));
                _isShownPriceUnknown |= _gateway != Gateway.PayPal;
                if (_billed != before && country != null)
                {
                    _billed = _billed with { Country = country };
                }

                return;
            }

            if (!result.Success)
            {
                Problems.Add($"Refused: {result.Messages[0].Message}");
                return;
            }

            if (_newLink != null)
            {
                _links[^1] = _newLink with { Country = country };
                return;
            }

            // What the customer sees counts, not an address of which they were told that it was not saved
            var goesTo = country ?? (isAsked ? (await LoadAsync()).ShippingAddress?.CountryCode : null);
            if (goesTo != null)
            {
                SetBilled(_billed with { Country = goesTo });
            }

            if (isAsked)
            {
                _isShownPriceUnknown = false;
            }
        }

        private async Task ChangeDeliveryRateAsync()
        {
            var cost = new[] { 4m, 14m, 9m, 24m }[_random.Next(4)];
            await _site.SetDeliveryCostAsync(_random.Next(2) == 0 ? "GB" : "FR", cost);
        }

        private async Task BillAsync(int step)
        {
            if (_isPaused)
            {
                return;
            }

            if (_skippedUntil is { } until)
            {
                await PassAsync((int)Math.Ceiling((until - DateTime.UtcNow).TotalDays));
                _skippedUntil = null;
            }

            var paid = Math.Round(_billed.Amount * _discount, 2);
            _bills.Add(new Bill($"in_{step}", _billed, paid, DateTime.UtcNow));
            Log.Add($"billed {paid} for {_billed.Quantity} to {_billed.Country}");
        }

        private async Task ApproveAsync()
        {
            if (_links.Count == 0)
            {
                return;
            }

            // Also a link of a change that was taken back or followed by another one
            var link = _links[_random.Next(_links.Count)];
            var isKnownAmount = _links.Count(l => l.Amount == link.Amount) > 1 || link.Amount == _billed.Amount ||
                                _earlier.Any(e => e.Terms.Amount == link.Amount) || _unclear.Any(t => t.Amount == link.Amount);
            _links.Remove(link);
            SetBilled(new Terms(link.Quantity, link.Country ?? (await LoadAsync()).ShippingAddress?.CountryCode ?? "GB", link.Amount));
            Count("approvals");

            // Sometimes the webhook is missing, and only the next payment tells
            var isReported = isKnownAmount || _random.Next(3) > 0;
            Log.Add($"approved {link.Amount} for {link.Quantity}{(isReported ? string.Empty : " (not reported)")}");
            _isShownPriceUnknown = !isReported;
            if (isReported)
            {
                await _site.ReportAsync(_subscription, link.Plan, link.Plan == null ? link.Quantity : null);
            }
        }

        private async Task PauseOrResumeAsync()
        {
            if (_gateway == Gateway.Braintree)
            {
                return;
            }

            var result = _isPaused
                ? await _site.Subscriptions.ResumeAsync(_subscription.Id)
                : await _site.Subscriptions.PauseAsync(_subscription.Id);
            _isPaused = !_isPaused;
            Count("pauses and resumes");
            Log.Add(_isPaused ? "paused" : "resumed");
            if (!result.Success)
            {
                Problems.Add($"Pause or resume: {result.Messages[0].Message}");
            }
        }

        private async Task SkipAsync()
        {
            if (_gateway != Gateway.Stripe || _isPaused || _skippedUntil != null || (await LoadAsync()).Status != SubscriptionStatus.Active)
            {
                return;
            }

            var result = await _site.Subscriptions.SkipNextDeliveryAsync(_subscription.Id);
            if (!result.Success)
            {
                Problems.Add($"Skip: {result.Messages[0].Message}");
                return;
            }

            _skippedUntil = result.ResultObject!.NextDeliverySkippedUntilUtc;
            _skippedAt = DateTime.UtcNow;
            Count("skips");
            Log.Add("skipped");

            // Stripe does not document the reason of this invoice. A full discount is on it as well.
            var price = _random.Next(2) * 1400;
            var webhook = await new StripeInvoiceWebhook
            {
                SubscriptionId = _subscription.ProviderSubscriptionId,
                Reason = new[] { "subscription_update", "subscription_cycle", "subscription_threshold" }[_random.Next(3)],
                SkippedUntil = _random.Next(2) == 0 ? _skippedUntil : null,
                Lines = [new(price, End: _skippedUntil)]
            }.SendAsync();
            await _site.HandleAsync(webhook);
            await using var db = _fixture.CreateDbContext();
            if (await db.SubscriptionInvoices.CountAsync() - 1 == _delivered.Count + _heldSkips)
            {
                return;
            }

            // Skipped when the next period was due: this can just as well be the covered renewal for that period
            var isDue = _skippedUntil < _skippedAt!.Value.AddMonths(1).AddMinutes(1);
            var last = await db.Orders.OrderByDescending(order => order.DateCreated).FirstAsync();
            if (price > 0 && isDue && last.Status == OrderStatus.OnHold)
            {
                _heldSkips++;
                Count("bills of nothing around a skip");
            }
            else
            {
                Problems.Add("A skipped delivery made an order");
            }
        }

        private Task ChangeDiscountAsync()
        {
            // PayPal does not report a payment of nothing
            decimal[] shares = _gateway == Gateway.PayPal ? [1m, 0.5m] : [1m, 0.5m, 0m];
            _discount = shares[_random.Next(shares.Length)];
            Log.Add($"pays {_discount:P0}");
            return Task.CompletedTask;
        }

        private async Task ReportByWebhookAsync()
        {
            switch (_gateway)
            {
                case Gateway.PayPal: // The merchant moves the subscription to another plan with the same price
                    Log.Add("another plan");
                    await _site.ReportAsync(_subscription, $"P-merchant-{++_plans}");
                    break;
                case Gateway.Braintree:
                    await _site.ReportAsync(_subscription);
                    break;
                case Gateway.Stripe when !_hasDelivery: // The merchant changes the price of one item
                    _unitPrice = _random.Next(10, 14);
                    SetBilled(_billed with { Amount = _unitPrice * _billed.Quantity });
                    _isShownPriceUnknown = false;
                    Log.Add($"price {_unitPrice}, quantity {_billed.Quantity} by webhook");
                    (await _site.Subscriptions.ProcessStatusWebhookAsync(
                        SubscriptionRenewalTestHost.ProviderAlias,
                        new SubscriptionWebhookData
                        {
                            ProviderSubscriptionId = _subscription.ProviderSubscriptionId,
                            Amount = _unitPrice,
                            Quantity = _billed.Quantity,
                            KeepsStatus = true
                        },
                        SubscriptionStatus.Active)).Success.ShouldBeTrue();
                    break;
            }

            Count("lifecycle webhooks");
        }

        private async Task DeliverNextAsync()
        {
            var bill = _bills[_random.Next(_bills.Count)];
            _bills.Remove(bill);
            var before = await LoadAsync();
            var renewal = await DeliverAsync(bill);
            _delivered.Add(bill);
            Check(bill, renewal, new Terms(before.Quantity, before.ShippingAddress?.CountryCode ?? "GB", before.GetRenewalTotal()));
            if (_skippedUntil != null && bill.At < _skippedUntil && (await LoadAsync()).NextDeliverySkippedUntilUtc != before.NextDeliverySkippedUntilUtc)
            {
                Problems.Add("A late payment ended the skip");
            }

            if (_random.Next(4) == 0)
            {
                Count("repeated webhooks");
                await DeliverAsync(_delivered[_random.Next(_delivered.Count)]);
            }
        }

        private Task<Invoice> DeliverAsync(Bill bill) => _site.RenewAsync(
            _subscription,
            bill.Paid,
            _gateway == Gateway.Stripe ? _hasDelivery ? 1 : bill.Terms.Quantity : null,
            _gateway switch { Gateway.Stripe => bill.At, Gateway.Braintree => bill.At.Date, _ => null },
            bill.Id,
            periodEnd: _gateway == Gateway.Stripe ? bill.At.AddMonths(1) : null,
            isRegularRenewal: _gateway == Gateway.Stripe || (_gateway == Gateway.Braintree && bill.Paid == 0m));

        private void Check(Bill bill, Invoice renewal, Terms shown)
        {
            var order = renewal.Orders!.Single();
            var quantity = order.LineItems!.Single().Quantity;
            var country = renewal.ShippingAddress.CountryCode;
            var isHeld = order.Status == OrderStatus.OnHold;
            Log.Add($"paid {bill.Paid} -> {quantity} to {country} {order.Status}");
            Count(isHeld ? "held" : "sent");
            if (renewal.Total != bill.Paid || renewal.Payments!.Sum(p => p.Amount) != bill.Paid)
            {
                Problems.Add($"The invoice is {renewal.Total}");
            }

            // Delivery to the address of today is right as well when it costs the same
            var possible = GetPossibleTerms(bill);
            var isRight = quantity == bill.Terms.Quantity &&
                          (!_hasDelivery || country == bill.Terms.Country || possible.Contains(bill.Terms with { Country = country! }));
            // A discount can make the amount exactly the price of the other order that is possible. That is a known limit, and
            // Merchello then also shows that order's price.
            if (!isHeld && !isRight && bill.Paid != bill.Terms.Amount && possible.Any(terms => terms.Amount == bill.Paid))
            {
                Count("discounts that look like another order");
                _isShownPriceUnknown = true;
            }
            else if (!isHeld && !isRight)
            {
                Problems.Add($"WRONG ORDER, not {bill.Terms}");
            }

            // Merchello does not know yet when a change without an answer was made. The payment can then be for an earlier
            // delivery to the same country as well, while the customer only knows of the address that is saved.
            possible.Add(shown);
            var isForEarlierDelivery = _hasDelivery && shown.Country != bill.Terms.Country &&
                                       GetEarlierTerms(bill).Any(terms => terms.Amount == bill.Paid && terms.Country == bill.Terms.Country);
            var isClear = possible.All(terms => terms.Quantity == possible[0].Quantity && (!_hasDelivery || terms.Country == possible[0].Country)) ||
                          (bill.Paid == bill.Terms.Amount &&
                           bill.Terms.Country == _billed.Country &&
                           !isForEarlierDelivery &&
                           possible.Where(terms => terms.Amount == bill.Paid).All(terms => terms.Quantity == bill.Terms.Quantity && terms.Country == bill.Terms.Country));
            if (isHeld && isClear && bill.Paid == 0m && bill.At <= _skippedAt)
            {
                // The skip was made before Merchello knew of this bill, so the two cannot be told apart
                Count("bills of nothing around a skip");
            }
            else if (isHeld && isClear)
            {
                Problems.Add($"HELD WITHOUT NEED: {OrderHoldState.GetDetails(order).Reason}");
            }
        }

        /// <summary>
        /// What the bill can be for, as far as Merchello can know.
        /// </summary>
        private List<Terms> GetPossibleTerms(Bill bill) =>
        [
            _billed,
            .. GetEarlierTerms(bill),
            .. _unclear,
            .. _links.Select(link => new Terms(link.Quantity, link.Country ?? _billed.Country, link.Amount))
        ];

        /// <summary>
        /// The terms that ended after the bill was made, as far as its billing date can tell.
        /// </summary>
        private List<Terms> GetEarlierTerms(Bill bill)
        {
            var since = _gateway switch
            {
                Gateway.Stripe => bill.At.AddMinutes(-11),
                Gateway.Braintree => bill.At.Date.AddDays(-1),
                _ => DateTime.MinValue
            };
            return _earlier.Where(e => e.Until >= since).Select(e => e.Terms).ToList();
        }

        private async Task CheckShownAsync()
        {
            var shown = (await _site.Subscriptions.GetDetailByIdAsync(_subscription.Id))!;
            if (!_isShownPriceUnknown && shown.RenewalTotal != _billed.Amount)
            {
                Problems.Add($"{shown.RenewalTotal} is shown and {_billed.Amount} is charged");
            }

            if (shown.Status == SubscriptionStatus.Paused != _isPaused)
            {
                Problems.Add($"{shown.Status} is shown, paused at the provider: {_isPaused}");
            }
        }

        private async Task PassAsync(int days)
        {
            var past = TimeSpan.FromDays(-Math.Max(1, days));
            Log.Add($"{-past.TotalDays} days");
            await using var db = _fixture.CreateDbContext();
            var saved = await db.Subscriptions.SingleAsync();
            saved.CurrentPeriodStart += past;
            saved.CurrentPeriodEnd += past;
            saved.NextBillingDate += past;
            saved.NextDeliverySkippedUntilUtc += past;
            saved.PausedAt += past;
            saved.ExtendedData = saved.ExtendedData.ToDictionary(
                item => item.Key,
                item => item.Key is "SubscriptionReplacedRenewalTerms" or "SubscriptionWithdrawnRenewalChanges" or "SubscriptionPendingRenewalChange"
                    ? Regex.Replace(
                        item.Value.ToString()!,
                        "(?<=\"(?:ReplacedAtUtc|WithdrawnAtUtc|RequestedAtUtc)\":\")[^\"]+",
                        match => (DateTime.Parse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) + past).ToString("O"))
                    : item.Value);
            await db.SaveChangesAsync();

            _skippedUntil += past;
            _skippedAt += past;
            for (var i = 0; i < _earlier.Count; i++)
            {
                _earlier[i] = _earlier[i] with { Until = _earlier[i].Until + past };
            }

            // Merchello keeps earlier terms for 90 days, and no provider reports a payment that late
            _bills = _bills.Select(bill => bill with { At = bill.At + past }).Where(bill => bill.At > DateTime.UtcNow.AddDays(-60)).ToList();
            _delivered = _delivered.Select(bill => bill with { At = bill.At + past }).ToList();
        }

        private async Task<Subscription> LoadAsync()
        {
            await using var db = _fixture.CreateDbContext();
            return await db.Subscriptions.AsNoTracking().SingleAsync();
        }

        private void Count(string what) => _counts[what] = _counts.GetValueOrDefault(what) + 1;
    }
}
