using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Email.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// Random parcels, cancellations, replacements, splits, deliveries, events, polls and catalogue edits. After every step the
/// stock is compared with a simple calculation that knows nothing of lines, bundles or stored records: per SKU, what is in
/// the parcels that Merchello has heard of and that still count, or what a "shipped" status took if that is more.
/// </summary>
[Collection("Integration Tests")]
public class ShipBobRandomParcelTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShipBobRandomParcelTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public Task EveryChangeIsReported_StockFollowsTheParcels(int seed) => RunAsync(seed, withStaffAndLostEvents: false);

    [Theory]
    [MemberData(nameof(Seeds))]
    public Task EventsAreLostAndStaffAct_StockFollowsWhatWasReported(int seed) => RunAsync(seed, withStaffAndLostEvents: true);

    /// <summary>
    /// The variables run other or more seeds, for a longer search by hand.
    /// </summary>
    public static TheoryData<int> Seeds()
    {
        var from = int.Parse(Environment.GetEnvironmentVariable("MERCHELLO_PARCEL_SEED") ?? "1");
        var count = int.Parse(Environment.GetEnvironmentVariable("MERCHELLO_PARCEL_SEEDS") ?? "32");
        return [.. Enumerable.Range(from, count)];
    }

    private sealed class ModelParcel
    {
        public int Id { get; init; }

        public string Status { get; set; } = "Processing";

        public int? Detail { get; set; }

        public Dictionary<string, int> Items { get; init; } = [];
    }

    private async Task RunAsync(int seed, bool withStaffAndLostEvents)
    {
        var random = new Random(seed);
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.AddBundleAsync(quantity: 2);
        var ordered = new Dictionary<string, int> { ["SKU-A"] = 3, ["SKU-B"] = 2, ["COMP"] = 4, ["PART"] = 2 };
        if (seed % 2 == 0)
        {
            await scenario.AddLineAsync("SKU-A", 1);
            ordered["SKU-A"]++;
        }

        if (seed % 4 < 2)
        {
            // A part of the bundle, ordered on its own as well.
            await scenario.AddLineAsync("COMP", 1);
            ordered["COMP"]++;
        }

        await SubscribeAsync();
        // ShipBob puts everything that was ordered in a parcel at once; goods are in no parcel only after a cancellation.
        List<ModelParcel> parcels = [new() { Id = 1, Items = new(ordered) }];
        List<string> log = [];
        var nextId = 2;
        var staffActed = false;

        // What Merchello can know: the parcels it heard of, and what a status took without them.
        Dictionary<int, ModelParcel> heardOf = [];
        var takenByStatus = ordered.ToDictionary(x => x.Key, _ => 0);
        var expectedEmails = 0;

        Publish();
        await scenario.PollAsync();

        for (var step = 0; step < 14; step++)
        {
            var op = random.Next(9);
            switch (op)
            {
                case 0 or 1: // a new parcel with some of what is left
                {
                    if (Pick(x => x.Status == "Processing" && x.Items.Values.Sum() > 1) is { } waiting && random.Next(3) > 0)
                    {
                        var some = waiting.Items.ToDictionary(x => x.Key, x => random.Next(0, x.Value + 1)).Where(x => x.Value > 0).ToDictionary();
                        if (some.Count == 0 || some.Values.Sum() == waiting.Items.Values.Sum())
                        {
                            continue;
                        }

                        foreach (var (key, q) in some)
                        {
                            waiting.Items[key] -= q;
                            if (waiting.Items[key] == 0)
                            {
                                waiting.Items.Remove(key);
                            }
                        }

                        parcels.Add(new ModelParcel { Id = nextId++, Items = some, Status = random.Next(3) == 0 ? "Processing" : "Completed" });
                        log.Add($"take {nextId - 1} {parcels[^1].Status} from {waiting.Id}: {string.Join(",", some.Select(x => $"{x.Key}x{x.Value}"))}");
                        break;
                    }

                    var items = Unassigned().Where(x => x.Value > 0).Select(x => (x.Key, Q: random.Next(0, x.Value + 1))).Where(x => x.Q > 0).ToDictionary(x => x.Key, x => x.Q);
                    if (items.Count == 0)
                    {
                        continue;
                    }

                    var p = new ModelParcel { Id = nextId++, Items = items, Status = random.Next(3) == 0 ? "Processing" : "Completed" };
                    parcels.Add(p);
                    log.Add($"new {p.Id} {p.Status} {string.Join(",", items.Select(x => $"{x.Key}x{x.Value}"))}");
                    break;
                }
                case 2:
                {
                    if (Pick(p => p.Status == "Processing") is not { } p)
                    {
                        continue;
                    }

                    p.Status = "Completed";
                    log.Add($"ship {p.Id}");
                    break;
                }
                case 3: // cancel a parcel that left
                {
                    if (Pick(Left) is not { } p)
                    {
                        continue;
                    }

                    Cancel(p);
                    log.Add($"cancel {p.Id}");
                    break;
                }
                case 4: // replace in one step
                {
                    if (Pick(Left) is not { } p)
                    {
                        continue;
                    }

                    Cancel(p);
                    parcels.Add(new ModelParcel { Id = nextId++, Items = new(p.Items), Status = "Completed" });
                    log.Add($"replace {p.Id} by {nextId - 1}");
                    break;
                }
                case 5: // split or merge
                {
                    var two = parcels.Where(Left).Take(2).ToList();
                    if (two.Count == 2 && random.Next(2) == 0)
                    {
                        two.ForEach(Cancel);
                        parcels.Add(new ModelParcel
                        {
                            Id = nextId++,
                            Status = "Completed",
                            Items = two.SelectMany(x => x.Items).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Sum(x => x.Value))
                        });
                        log.Add($"merge {two[0].Id}+{two[1].Id} into {nextId - 1}");
                        break;
                    }

                    if (Pick(x => Left(x) && x.Items.Values.Sum() > 1) is not { } p)
                    {
                        continue;
                    }

                    Cancel(p);
                    var first = p.Items.ToDictionary(x => x.Key, x => random.Next(0, x.Value + 1));
                    foreach (var part in new[] { first, p.Items.ToDictionary(x => x.Key, x => x.Value - first[x.Key]) })
                    {
                        var items = part.Where(x => x.Value > 0).ToDictionary(x => x.Key, x => x.Value);
                        if (items.Count > 0)
                        {
                            parcels.Add(new ModelParcel { Id = nextId++, Status = "Completed", Items = items });
                        }
                    }

                    log.Add($"split {p.Id}");
                    break;
                }
                case 6:
                {
                    if (Pick(p => Left(p) && p.Detail == null) is not { } p)
                    {
                        continue;
                    }

                    p.Detail = 203;
                    log.Add($"deliver {p.Id}");
                    break;
                }
                case 7: // the merchant edits the products
                {
                    var edit = new[] { "sku", "removed", "quantity", "no bundle" }[random.Next(4)];
                    log.Add($"edit {edit}");
                    await scenario.EditCatalogueAsync(edit);
                    break;
                }
                case 8 when withStaffAndLostEvents: // staff act
                {
                    var order = await scenario.GetOrderAsync();
                    if (random.Next(2) == 0)
                    {
                        if (order.Status is OrderStatus.Processing or OrderStatus.PartiallyShipped)
                        {
                            log.Add("staff hold");
                            staffActed = true;
                            await StaffStatusAsync(scenario, OrderStatus.OnHold);
                        }
                        else if (order.Status == OrderStatus.OnHold)
                        {
                            log.Add("staff release");
                            await StaffStatusAsync(scenario, OrderStatus.Processing);
                        }
                    }
                    else if (order.Status is OrderStatus.Processing or OrderStatus.PartiallyShipped &&
                             !order.ExtendedData.ContainsKey("Fulfilment:StatusAllocatedQuantities") &&
                             order.Shipments!.FirstOrDefault(s => s.Status == ShipmentStatus.Shipped) is { } sent)
                    {
                        log.Add($"staff cancel {sent.ProviderShipmentId}");
                        staffActed = true;
                        await StaffCancelParcelAsync(scenario, sent.ProviderShipmentId!);
                    }

                    await CheckAsync();
                    continue;
                }
                default: continue;
            }

            if (parcels.All(p => p.Status == "Cancelled"))
            {
                // Everything cancelled ends the order; keep it going with a parcel that waits.
                parcels.Add(new ModelParcel { Id = nextId++, Items = Unassigned().Where(x => x.Value > 0).ToDictionary(x => x.Key, x => x.Value) });
                log.Add($"wait {nextId - 1}");
            }

            Publish();
            for (var i = random.Next(3); i > 0; i--)
            {
                if (random.Next(2) == 0)
                {
                    await PollAsync();
                }
                else if (!withStaffAndLostEvents || random.Next(2) == 0)
                {
                    await EventAsync();
                }
            }

            if (!withStaffAndLostEvents)
            {
                await EventAsync();
            }
        }

        Publish();
        await EventAsync();
        await EventAsync();
        await PollAsync();
        (await CountShippedEmailsAsync()).ShouldBe(expectedEmails, string.Join(" | ", log));
        return;

        bool Left(ModelParcel p) => p.Status == "Completed";

        void Cancel(ModelParcel p)
        {
            p.Status = "Cancelled";
            p.Detail = null;
        }

        Dictionary<string, int> Unassigned() => ordered.ToDictionary(
            x => x.Key, x => x.Value - parcels.Where(p => p.Status != "Cancelled").Sum(p => p.Items.GetValueOrDefault(x.Key)));

        void Publish() => scenario.Api.SetOrder(
            ShipBobOrderScenario.ShipBobOrderId, scenario.OrderId, "Processing",
            ordered.Select(x => (x.Key, x.Value)).ToArray(),
            parcels.OrderBy(_ => random.Next()).Select(p => Parcel(
                p.Id, p.Status, p.Items.Select(i => (i.Key, i.Value)).ToArray(), p.Detail, p.Detail == 203 ? "Delivered" : null, $"T{p.Id}")).ToArray());

        ModelParcel? Pick(Func<ModelParcel, bool> filter)
        {
            var candidates = parcels.Where(filter).ToList();
            return candidates.Count == 0 ? null : candidates[random.Next(candidates.Count)];
        }

        async Task PollAsync()
        {
            log.Add("poll");
            var before = (await scenario.GetOrderAsync()).Status;
            await scenario.PollAsync();
            var after = (await scenario.GetOrderAsync()).Status;
            if (!IsSent(before) && IsSent(after))
            {
                takenByStatus = new Dictionary<string, int>(ordered);
            }

            await CheckAsync();
        }

        async Task EventAsync()
        {
            log.Add("event");
            var id = parcels[random.Next(parcels.Count)].Id;
            (await scenario.SendEventAsync("order.shipped", id)).ShouldBe(200, string.Join(" | ", log));
            foreach (var parcel in parcels)
            {
                if (Left(parcel) && heardOf.TryAdd(parcel.Id, parcel))
                {
                    expectedEmails += parcel.Detail == 203 ? 0 : 1;
                }
                else if (parcel.Status == "Cancelled" && heardOf.Remove(parcel.Id))
                {
                    foreach (var (sku, quantity) in parcel.Items)
                    {
                        takenByStatus[sku] = Math.Max(0, takenByStatus[sku] - quantity);
                    }
                }
            }

            await CheckAsync();
        }

        async Task CheckAsync()
        {
            var status = (await scenario.GetOrderAsync()).Status;
            foreach (var (sku, quantity) in ordered)
            {
                var trace = $"{sku}, seed {seed}: {string.Join(" | ", log)} => {status}";
                var (stock, reserved) = await scenario.GetStockAsync(sku);
                var taken = ShipBobOrderScenario.Stock - stock;
                var own = reserved - ShipBobOrderScenario.ReservedByOthers;
                if (!staffActed)
                {
                    taken.ShouldBe(Math.Max(takenByStatus[sku], heardOf.Values.Sum(p => p.Items.GetValueOrDefault(sku))), trace);
                }

                taken.ShouldBeInRange(0, quantity, trace);
                own.ShouldBe(status == OrderStatus.Completed ? 0 : quantity - taken, trace);
            }
        }
    }

    private static bool IsSent(OrderStatus status) => status is OrderStatus.Shipped or OrderStatus.Completed;

    private async Task StaffStatusAsync(ShipBobOrderScenario scenario, OrderStatus status)
    {
        (await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = scenario.OrderId,
            NewStatus = status
        })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task StaffCancelParcelAsync(ShipBobOrderScenario scenario, string providerShipmentId)
    {
        var id = (await scenario.GetOrderAsync()).Shipments!.Single(s => s.ProviderShipmentId == providerShipmentId).Id;
        (await _fixture.GetService<IShipmentService>().UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = id,
            NewStatus = ShipmentStatus.Cancelled
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<int> CountShippedEmailsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.OutboundDeliveries.CountAsync(
            d => d.DeliveryType == OutboundDeliveryType.Email && d.Topic == Constants.EmailTopics.ShipmentShipped);
    }

    private async Task SubscribeAsync()
    {
        _fixture.DbContext.EmailConfigurations.Add(new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "shipped",
            Topic = Constants.EmailTopics.ShipmentShipped,
            Enabled = true,
            TemplatePath = "TestTemplate.cshtml",
            ToExpression = "buyer@example.com",
            SubjectExpression = "Subject"
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
