using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ReleaseSupplierFulfilmentProposalHandler(
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IFulfilmentSubmissionService fulfilmentSubmissionService,
    IStoreContext? storeContext = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : IMcpProposalHandler
{
    private const string AskSupplier =
        "Check the fulfilment status of the order and the delivery history under Emails and Webhooks, and ask the supplier. " +
        "Release it again in the Backoffice only when the supplier does not have it.";

    private static readonly TimeSpan WaitForOtherProposals = TimeSpan.FromSeconds(15);

    // The provider stopped at its own settings, before it contacted the supplier
    private static readonly string[] FailedBeforeSending =
    [
        nameof(ErrorClassification.ConfigurationError),
        nameof(ErrorClassification.PermissionError)
    ];

    public McpActionKind ActionKind => McpActionKind.ReleaseSupplierFulfilment;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write, MerchelloPermissions.Orders.Fulfil];

    public bool RequiresTypedConfirm => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "RELEASE FULFILMENT";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<ReleaseFulfilmentPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        if (payload.OrderId == Guid.Empty)
        {
            return McpProposalResult.Rejected("orderId is required.");
        }

        var order = await invoiceService.GetOrderWithDetailsAsync(payload.OrderId, ct);
        if (order == null || !order.StoreId.MatchesStoreScope(storeContext))
        {
            return McpProposalResult.Rejected($"Order '{payload.OrderId}' was not found.");
        }

        if (!string.IsNullOrWhiteSpace(order.FulfilmentProviderReference))
        {
            return McpProposalResult.Rejected(
                $"Order '{order.Id:D}' has already been submitted for fulfilment (Ref: {order.FulfilmentProviderReference}).");
        }

        if ((await FindRunningReleaseAsync(order.Id, null, ct))?.Message is { } runningRelease)
        {
            return McpProposalResult.Rejected(runningRelease);
        }

        if (await FindEarlierReleaseAsync(order, ct) is { } earlierRelease)
        {
            return McpProposalResult.Rejected(earlierRelease);
        }

        var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
        if (invoice == null || invoice.IsDeleted || invoice.IsCancelled || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return McpProposalResult.Rejected("Associated invoice is missing or cancelled.");
        }

        // Single source of truth payment status (sync)
        var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        if (paymentStatus.Status != InvoicePaymentStatus.Paid)
        {
            return McpProposalResult.Rejected(
                $"Cannot stage Supplier Direct fulfilment release for invoice {invoice.InvoiceNumber}: payment status is '{paymentStatus.Status}' (must be Paid).");
        }

        IReadOnlyList<string> targetIds = [$"order:{order.Id:D}"];
        var payloadJson = McpProposalJson.Serialize(args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var preview = new McpProposalPreview
        {
            Skipped = args.Ignored,
            AffectedCount = 1,
            Metadata = new Dictionary<string, object?>
            {
                ["orderId"] = order.Id,
                ["invoiceId"] = invoice.Id,
                ["invoiceNumber"] = invoice.InvoiceNumber,
                ["paymentStatus"] = paymentStatus.Status.ToString()
            }
        };

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Release Supplier Fulfilment ({invoice.InvoiceNumber})",
                Summary = $"Explicitly release paid order {order.Id:D} (invoice {invoice.InvoiceNumber}) to Supplier Direct fulfilment.",
                PayloadJson = payloadJson,
                Preview = preview,
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = RequiresTypedConfirm,
                ConfirmationPhrase = BuildConfirmationPhrase(preview),
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<ReleaseFulfilmentPayload>(McpProposalJson.Options)!;
        var order = await invoiceService.GetOrderWithDetailsAsync(change.OrderId, ct);
        if (order == null || !order.StoreId.MatchesStoreScope(storeContext))
        {
            return null;
        }

        var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
        var label = $"Order: {order.Id:D}";
        return McpProposalState.ForExisting(
            label,
            new JsonObject { ["orderId"] = order.Id.ToString("D") },
            [
                new McpProposalChangeItem
                {
                    Entity = label,
                    Field = "FulfilmentSubmission",
                    OldValue = string.IsNullOrWhiteSpace(order.FulfilmentProviderReference)
                        ? $"not submitted (order status {order.Status})"
                        : $"submitted ({order.FulfilmentProviderReference})",
                    NewValue = $"released to the supplier (invoice {invoice?.InvoiceNumber})",
                    Note = "The supplier receives this order. The order status becomes Processing and a shipment is prepared."
                }
            ]);
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var orderId = payload.TryGetProperty("orderId", out var el) && Guid.TryParse(el.GetString(), out var id)
            ? id
            : Guid.Empty;
        var order = await invoiceService.GetOrderWithDetailsAsync(orderId, ct);
        if (order != null && !order.StoreId.MatchesStoreScope(storeContext))
        {
            order = null;
        }
        object snap = order == null
            ? new { missing = true, orderId }
            : new
            {
                missing = false,
                order.Id,
                order.Status,
                order.FulfilmentProviderReference,
                order.FulfilmentSubmittedAt
            };

        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var payload = McpProposalJson.Read<ReleaseFulfilmentPayload>(JsonNode.Parse(proposal.PayloadJson ?? "{}")!);
        context.Progress.NothingSavedText = "Nothing was sent to the supplier.";
        context.Progress.IsNothingStarted = true;
        var before = await ReadOrderAsync(payload.OrderId, ct);
        if (before == null)
        {
            return McpProposalResult.NotApplied($"Order '{payload.OrderId}' was not found.");
        }

        var otherProposal = await WaitForProposalsApprovedLaterAsync(payload.OrderId, proposal.Id, ct);
        before = await ReadOrderAsync(payload.OrderId, ct);
        if (before == null)
        {
            return McpProposalResult.NotApplied($"Order '{payload.OrderId}' was not found.");
        }

        if ((otherProposal ?? await FindEarlierReleaseAsync(before, ct)) is { } earlierRelease)
        {
            return McpProposalResult.NotApplied(earlierRelease);
        }

        // The supplier is contacted before the outcome is saved, so from here on a failure does not say what the supplier has
        context.Progress.SetUnknown($"It is not certain whether the supplier received this order. {AskSupplier}");
        var submitResult = await fulfilmentSubmissionService.SubmitOrderAsync(
            new SubmitFulfilmentOrderParameters
            {
                OrderId = payload.OrderId,
                Source = FulfilmentSubmissionSource.ExplicitRelease,
                RequirePaidInvoice = true
            },
            ct);

        // A warning (for example "already in progress") is a success without a reference
        if (submitResult.Success && !string.IsNullOrWhiteSpace(submitResult.ResultObject?.FulfilmentProviderReference))
        {
            return McpProposalResult.Applied(new
            {
                orderId = submitResult.ResultObject.Id,
                providerReference = submitResult.ResultObject.FulfilmentProviderReference,
                submittedAt = submitResult.ResultObject.FulfilmentSubmittedAt
            });
        }

        var after = await ReadOrderAsync(payload.OrderId, CancellationToken.None);
        if (after != null && !string.IsNullOrWhiteSpace(after.FulfilmentProviderReference))
        {
            context.Progress.SetUnknown(
                $"The order was sent to the supplier (reference {McpProposalText.Quote(after.FulfilmentProviderReference)}), and then something went wrong. {AskSupplier}");
        }
        else if (after != null && WasNotSent(before, after, submitResult))
        {
            context.Progress.SetCertain($"The supplier did not receive the order. The status of the order is {after.Status}.");
        }

        var failed = McpProposalResult.NotApplied(submitResult, "Failed to release order for fulfilment.");
        foreach (var warning in submitResult.Messages.Where(m => m.ResultMessageType == ResultMessageType.Warning))
        {
            failed.AddErrorMessage(warning.Message ?? string.Empty);
        }

        return failed;
    }

    private async Task<Order?> ReadOrderAsync(Guid orderId, CancellationToken ct)
    {
        var order = await invoiceService.GetOrderWithDetailsAsync(orderId, ct);
        return order != null && order.StoreId.MatchesStoreScope(storeContext) ? order : null;
    }

    /// <summary>
    /// Whether it is certain that the supplier was not contacted. The service marks the order before it contacts the
    /// supplier, so an order without that mark was never sent.
    /// </summary>
    private static bool WasNotSent(Order before, Order after, CrudResult<Order> result)
    {
        var isUntouched = after.Status == before.Status &&
                          after.FulfilmentProviderConfigurationId == before.FulfilmentProviderConfigurationId &&
                          after.FulfilmentErrorMessage == before.FulfilmentErrorMessage &&
                          after.DateUpdated == before.DateUpdated;
        var isOutcomeSaved = !string.IsNullOrWhiteSpace(after.FulfilmentErrorMessage) &&
                             result.Messages.Any(m => m.Message == after.FulfilmentErrorMessage);
        return isUntouched || (isOutcomeSaved && FailedBeforeContact(after));
    }

    private static bool FailedBeforeContact(Order order) =>
        order.ExtendedData.TryGetValue("Fulfilment:ErrorCode", out var code) &&
        FailedBeforeSending.Contains(code.UnwrapJsonElement()?.ToString());

    /// <summary>
    /// Lets only one of several proposals for the same order go on when they are approved at the same moment. The one
    /// approved first waits until the others are finished; the others stop. Returns why this one must stop.
    /// </summary>
    private async Task<string?> WaitForProposalsApprovedLaterAsync(Guid orderId, Guid proposalId, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (await FindRunningReleaseAsync(orderId, proposalId, ct) is { } running)
        {
            if (!running.WasApprovedLater || Stopwatch.GetElapsedTime(started) > WaitForOtherProposals)
            {
                return running.Message;
            }

            await Task.Delay(100, ct);
        }

        return null;
    }

    /// <summary>
    /// Finds another proposal that is releasing this order right now, the one approved first when there are several.
    /// </summary>
    private async Task<RunningRelease?> FindRunningReleaseAsync(Guid orderId, Guid? currentProposalId, CancellationToken ct)
    {
        if (efCoreScopeProvider == null)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var targetId = orderId.ToString("D");
        var proposals = await scope.ExecuteWithContextAsync(db => db.McpActionProposals
            .AsNoTracking()
            .Where(p => p.ActionKind == McpActionKind.ReleaseSupplierFulfilment &&
                        p.TargetIdsJson!.Contains(targetId) &&
                        (p.Status == McpProposalStatus.Executing || p.Id == currentProposalId))
            .Select(p => new { p.Id, ApprovedAt = p.ConfirmedAtUtc ?? p.DateUpdatedUtc })
            .ToListAsync(ct));
        scope.Complete();

        var ordered = proposals.OrderBy(p => p.ApprovedAt).ThenBy(p => p.Id).ToList();
        var other = ordered.FirstOrDefault(p => p.Id != currentProposalId);
        return other == null
            ? null
            : new RunningRelease(
                WasApprovedLater: ordered[0].Id == currentProposalId,
                $"Another proposal to release this order was approved at {other.ApprovedAt:yyyy-MM-dd HH:mm} UTC and is still being carried out. " +
                $"Wait for its result before you do anything else. If it does not finish: {AskSupplier}");
    }

    /// <summary>
    /// Finds an earlier release whose outcome is not known, or an order for the supplier that is already on its way, so
    /// a second approval cannot order twice.
    /// </summary>
    private async Task<string?> FindEarlierReleaseAsync(Order order, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(order.FulfilmentProviderReference))
        {
            return $"The order was already released to the supplier (reference {McpProposalText.Quote(order.FulfilmentProviderReference)}).";
        }

        if (order.Status == OrderStatus.Processing && order.FulfilmentProviderConfigurationId.HasValue && string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage))
        {
            return $"An earlier release of this order started at {order.DateUpdated:yyyy-MM-dd HH:mm} UTC and its outcome was not saved. The supplier may already have the order. {AskSupplier}";
        }

        if (!string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage) && !FailedBeforeContact(order))
        {
            return $"An earlier release of this order ended with an error, and the supplier may already have the order. The error was {McpProposalText.Quote(order.FulfilmentErrorMessage, 300)}. {AskSupplier}";
        }

        if (efCoreScopeProvider == null)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var (delivery, proposalDate) = await scope.ExecuteWithContextAsync(async db =>
        {
            var sent = await db.OutboundDeliveries
                .AsNoTracking()
                .Where(d => d.EntityId == order.Id &&
                            d.Topic == Constants.EmailTopics.FulfilmentSupplierOrder &&
                            d.Status != OutboundDeliveryStatus.Failed &&
                            d.Status != OutboundDeliveryStatus.Abandoned)
                .OrderByDescending(d => d.DateCreated)
                .Select(d => new { d.EmailRecipients, d.DateCreated, d.Status })
                .FirstOrDefaultAsync(ct);
            var targetId = order.Id.ToString("D");
            var attempt = await db.McpActionProposals
                .AsNoTracking()
                .Where(p => p.ActionKind == McpActionKind.ReleaseSupplierFulfilment &&
                            p.TargetIdsJson!.Contains(targetId) &&
                            p.Status == McpProposalStatus.Failed &&
                            McpProposalErrorCodes.MayBePartlySaved.Contains(p.ErrorCode!))
                .OrderByDescending(p => p.DateUpdatedUtc)
                .Select(p => (DateTime?)(p.ConfirmedAtUtc ?? p.DateUpdatedUtc))
                .FirstOrDefaultAsync(ct);
            return (sent, attempt);
        });
        scope.Complete();

        if (delivery != null)
        {
            return $"An email with this order was made for the supplier at {delivery.DateCreated:yyyy-MM-dd HH:mm} UTC " +
                   $"(to {McpProposalText.Quote(delivery.EmailRecipients)}, status {delivery.Status}). {AskSupplier}";
        }

        return proposalDate.HasValue
            ? $"An earlier proposal to release this order was approved at {proposalDate:yyyy-MM-dd HH:mm} UTC and its outcome is not certain. {AskSupplier}"
            : null;
    }

    private sealed record RunningRelease(bool WasApprovedLater, string Message);

    private sealed class ReleaseFulfilmentPayload
    {
        public Guid OrderId { get; set; }
    }
}
