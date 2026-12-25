using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <inheritdoc />
public class OrderHoldService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInvoiceService invoiceService,
    ICustomOrderStatusService customOrderStatusService,
    IBackorderPromotionService backorderPromotionService,
    IPaymentService paymentService,
    ILogger<OrderHoldService> logger) : IOrderHoldService
{
    /// <summary>
    /// The longest reason that fits comfortably on the timeline.
    /// </summary>
    public const int MaxReasonLength = 500;

    private const string ChangedMessage = "The order changed since you opened it. Check it again before you decide.";

    /// <inheritdoc />
    public async Task<IReadOnlyList<OrderHold>> GetHoldsAsync(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var holds = await scope.ExecuteWithContextAsync(async db =>
        {
            List<OrderHold> found = [];
            foreach (var order in await LoadHeldOrdersAsync(db, db.Orders.Where(o => o.InvoiceId == invoiceId), cancellationToken))
            {
                found.Add(await DescribeAsync(db, order, order.Invoice!.Payments ?? [], cancellationToken));
            }

            return found;
        });
        scope.Complete();
        return holds;
    }

    /// <inheritdoc />
    public async Task<CrudResult<OrderStatus?>> ReleaseAsync(
        ReleaseOrderHoldParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<OrderStatus?>();
        if (ValidateReason(parameters.Reason, result) is not { } reason)
        {
            return result;
        }

        if (await FindOrderAsync(parameters.OrderId, cancellationToken) is not { } order)
        {
            result.AddErrorMessage("Order not found.");
            return result;
        }

        if (order.Hold is not { } hold)
        {
            result.AddWarningMessage("The order is no longer on hold.");
            return result;
        }

        if (!IsStillAsSeen(hold, parameters))
        {
            result.AddWarningMessage(ChangedMessage);
            return result;
        }

        var newStatus = parameters.NewStatus ?? hold.ReleaseStatus;
        if (newStatus == OrderStatus.OnHold)
        {
            result.AddErrorMessage("A release needs a status other than On Hold.");
            return result;
        }

        // Once the status is saved, everything that waits for it must run, also when the browser has gone.
        var update = await invoiceService.UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters
            {
                OrderId = parameters.OrderId,
                NewStatus = newStatus,
                Reason = parameters.PublicReason,
                ExpectedCurrentStatus = OrderStatus.OnHold,
                IsStillWanted = async (db, lockedOrder, ct) =>
                {
                    // Everything staff agreed to is checked again: a payment, a dispute or missing stock may be new.
                    var payments = await OrderHoldState.GetPaymentsPastLocks(db, lockedOrder.InvoiceId).AsNoTracking().ToListAsync(ct);
                    var current = await DescribeAsync(db, lockedOrder, payments, ct);
                    return current.ReleaseStatus == hold.ReleaseStatus && IsStillAsSeen(current, parameters);
                },
                StaffNote = CreateStaffNote(
                    $"Hold released. The order is now {newStatus.ToLabel()}. Reason: {reason}",
                    parameters.AuthorId,
                    parameters.AuthorName)
            },
            CancellationToken.None);
        if (!TryAccept(update, result))
        {
            return result;
        }

        await FinishReleaseAsync(order, hold, newStatus);
        result.ResultObject = await GetStatusAsync(parameters.OrderId) ?? newStatus;
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<OrderStatus?>> PlaceAsync(
        PlaceOrderHoldParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<OrderStatus?>();
        if (ValidateReason(parameters.Reason, result) is not { } reason)
        {
            return result;
        }

        if (await FindOrderAsync(parameters.OrderId, cancellationToken) is not { } order)
        {
            result.AddErrorMessage("Order not found.");
            return result;
        }

        if (!order.CanPlaceHold)
        {
            result.AddErrorMessage(order.Status == OrderStatus.OnHold
                ? "The order is already on hold."
                : $"An order that is {order.Status.ToLabel()} cannot be put on hold.");
            return result;
        }

        var update = await invoiceService.UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters
            {
                OrderId = parameters.OrderId,
                NewStatus = OrderStatus.OnHold,
                ExpectedCurrentStatus = order.Status,
                HoldDetails = new OrderHoldDetails(reason, parameters.AuthorName ?? "Staff"),
                StaffNote = CreateStaffNote(
                    $"Order put on hold. Reason: {reason}",
                    parameters.AuthorId,
                    parameters.AuthorName)
            },
            CancellationToken.None);
        if (TryAccept(update, result))
        {
            result.ResultObject = OrderStatus.OnHold;
        }

        return result;
    }

    private static bool IsStillAsSeen(OrderHold hold, ReleaseOrderHoldParameters parameters) =>
        hold.Version == parameters.HoldVersion && !hold.Warnings.Except(parameters.AcknowledgedWarnings).Any();

    /// <summary>
    /// What a release does after the order has left its hold. The release itself stands, so a failure here is only logged.
    /// </summary>
    private async Task FinishReleaseAsync(OrderState order, OrderHold hold, OrderStatus newStatus)
    {
        try
        {
            // A label that means "on hold" would keep showing the order as held.
            if (order.HoldLabelId is { } labelId &&
                await FindOrderAsync(hold.OrderId, CancellationToken.None) is { Hold: null } current &&
                current.CustomStatusId == labelId)
            {
                await customOrderStatusService.AssignToOrderAsync(
                    new AssignCustomOrderStatusParameters { OrderId = hold.OrderId },
                    CancellationToken.None);
            }

            // Stock that arrived during the hold did not promote this order, and nothing else would until the next delivery.
            if (newStatus == OrderStatus.AwaitingStock && order.WarehouseId != Guid.Empty)
            {
                await backorderPromotionService.PromoteAwaitingStockOrdersAsync(
                    Guid.Empty,
                    order.WarehouseId,
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Order {OrderId} was released, but the follow-up failed.", hold.OrderId);
        }
    }

    private async Task<OrderState?> FindOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var state = await scope.ExecuteWithContextAsync(async db =>
        {
            var order = await db.Orders
                .AsNoTracking()
                .Include(o => o.Invoice)
                .Include(o => o.CustomOrderStatus)
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order?.Invoice is not { IsDeleted: false })
            {
                return null;
            }

            var held = await LoadHeldOrdersAsync(db, db.Orders.Where(o => o.Id == orderId), cancellationToken);
            return new OrderState(
                order.Status,
                order.WarehouseId,
                order.CanBePutOnHold(),
                order.CustomOrderStatusId,
                order.CustomOrderStatus?.MappedOrderStatus == OrderStatus.OnHold ? order.CustomOrderStatusId : null,
                held.Count > 0 ? await DescribeAsync(db, held[0], held[0].Invoice!.Payments ?? [], cancellationToken) : null);
        });
        scope.Complete();
        return state;
    }

    private async Task<OrderStatus?> GetStatusAsync(Guid orderId)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var status = await scope.ExecuteWithContextAsync(async db =>
            await db.Orders.Where(o => o.Id == orderId).Select(o => (OrderStatus?)o.Status).FirstOrDefaultAsync());
        scope.Complete();
        return status;
    }

    private static async Task<List<Order>> LoadHeldOrdersAsync(
        MerchelloDbContext db,
        IQueryable<Order> orders,
        CancellationToken cancellationToken)
    {
        var held = await orders
            .AsNoTracking()
            .Include(o => o.LineItems)
            .Include(o => o.Shipments)
            .AsSplitQuery()
            .Where(o => o.Status == OrderStatus.OnHold)
            .ToListAsync(cancellationToken);
        if (held.Count == 0)
        {
            return held;
        }

        // Read separately: joined to the order it can deadlock with an invoice edit on SQL Server.
        var invoiceId = held[0].InvoiceId;
        var invoice = await db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted && !i.IsCancelled, cancellationToken);
        if (invoice == null)
        {
            return [];
        }

        held.ForEach(order => order.Invoice = invoice);
        return held;
    }

    private async Task<OrderHold> DescribeAsync(
        MerchelloDbContext db,
        Order order,
        IEnumerable<Payment> payments,
        CancellationToken cancellationToken)
    {
        var invoice = order.Invoice!;
        var owner = await OrderHoldState.GetOwnerAsync(db, order, cancellationToken);
        var details = OrderHoldState.GetDetails(order);
        var isDisputed = payments.Any(p => p.IsDisputed);
        var releaseStatus = OrderHoldState.GetReleaseStatus(order);
        var payment = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });
        var paymentStatus = payment.Status;

        List<OrderHoldWarning> warnings = [];
        if (isDisputed)
        {
            warnings.Add(OrderHoldWarning.OpenDispute);
        }

        if (paymentStatus is InvoicePaymentStatus.Unpaid or InvoicePaymentStatus.AwaitingPayment or InvoicePaymentStatus.PartiallyPaid)
        {
            warnings.Add(OrderHoldWarning.NotFullyPaid);
        }
        else if (paymentStatus is InvoicePaymentStatus.PartiallyRefunded or InvoicePaymentStatus.Refunded or InvoicePaymentStatus.ChargedBack)
        {
            warnings.Add(OrderHoldWarning.Refunded);
        }

        if (releaseStatus is OrderStatus.AwaitingStock or OrderStatus.ReadyToFulfill &&
            await OrderStock.IsShortAsync(db, order, cancellationToken))
        {
            warnings.Add(OrderHoldWarning.MissingStock);
        }

        if (PostPurchaseInvoiceState.ReadPendingCharge(invoice.ExtendedData) != null)
        {
            warnings.Add(OrderHoldWarning.PendingPostPurchaseCharge);
        }

        if (PostPurchaseInvoiceState.NeedsReview(invoice.ExtendedData))
        {
            warnings.Add(OrderHoldWarning.PostPurchaseItemMissing);
        }

        return new OrderHold
        {
            OrderId = order.Id,
            Version = OrderHoldState.GetVersion(order),
            Source = GetSource(order, owner, details, isDisputed),
            PlacedByName = details.StaffName,
            PlacedAtUtc = OrderHoldState.GetPlacedAtUtc(order),
            Reason = details.Reason,
            ReleaseStatus = releaseStatus,
            IsPaid = paymentStatus == InvoicePaymentStatus.Paid,
            IsSettled = PaymentForDelivery.IsSettled(payment, order, invoice.Total),
            Warnings = warnings
        };
    }

    private static OrderHoldSource GetSource(Order order, OrderHoldOwner owner, OrderHoldDetails details, bool isDisputed) =>
        owner switch
        {
            OrderHoldOwner.PostPurchase => OrderHoldSource.PostPurchase,
            OrderHoldOwner.FulfilmentProvider => OrderHoldSource.FulfilmentProvider,
            _ when details.StaffName != null => OrderHoldSource.Staff,
            _ when isDisputed => OrderHoldSource.Dispute,
            // The flag stays on the order after a release. A later hold gives its own reason.
            _ when details.Reason == null && LatePaymentHandler.WasHeldForLatePayment(order) => OrderHoldSource.LatePayment,
            _ => details.Reason == null ? OrderHoldSource.Unknown : OrderHoldSource.System
        };

    private static string? ValidateReason(string? reason, CrudResult<OrderStatus?> result)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            result.AddErrorMessage("A reason is required.");
            return null;
        }

        if (trimmed.Length > MaxReasonLength)
        {
            result.AddErrorMessage($"The reason can have at most {MaxReasonLength} characters.");
            return null;
        }

        return trimmed;
    }

    private static bool TryAccept(CrudResult<bool> update, CrudResult<OrderStatus?> result)
    {
        if (update is { Success: true, ResultObject: true })
        {
            return true;
        }

        if (update.Success)
        {
            result.AddWarningMessage(ChangedMessage);
        }
        else
        {
            result.Messages.AddRange(update.Messages);
        }

        return false;
    }

    private static InvoiceNote CreateStaffNote(string description, Guid? authorId, string? authorName) => new()
    {
        DateCreated = DateTime.UtcNow,
        AuthorId = authorId,
        Author = authorName ?? "Staff",
        Description = description,
        VisibleToCustomer = false
    };

    private sealed record OrderState(
        OrderStatus Status,
        Guid WarehouseId,
        bool CanPlaceHold,
        Guid? CustomStatusId,
        Guid? HoldLabelId,
        OrderHold? Hold);
}
