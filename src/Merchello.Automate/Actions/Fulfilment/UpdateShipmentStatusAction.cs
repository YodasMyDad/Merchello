using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Fulfilment;

[Action(
    MerchelloAutomateConstants.ActionAliases.UpdateShipmentStatus,
    "Update Shipment Status",
    Description = "Transitions a Merchello shipment status and optionally updates carrier tracking information.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-truck",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Fulfil)]
public sealed class UpdateShipmentStatusAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<UpdateShipmentStatusActionSettings, UpdateShipmentStatusActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<UpdateShipmentStatusActionSettings>();
        if (!TryParseRequiredGuid(settings.ShipmentId, nameof(settings.ShipmentId), out var shipmentId, out var err))
        {
            return err!;
        }

        if (!TryParseOptionalEnum<ShipmentStatus>(settings.NewStatus, nameof(settings.NewStatus), out var parsedStatus, out var statusErr))
        {
            return statusErr!;
        }

        if (parsedStatus is not { } targetStatus)
        {
            return FailValidation("New status is required.");
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInShipmentStoreScopeAsync(scope.ServiceProvider, context, shipmentId, async () =>
        {
            var shipmentService = scope.ServiceProvider.GetRequiredService<IShipmentService>();

            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await shipmentService.UpdateShipmentStatusAsync(
                new UpdateShipmentStatusParameters
                {
                    ShipmentId = shipmentId,
                    NewStatus = targetStatus,
                    Carrier = string.IsNullOrWhiteSpace(settings.Carrier) ? null : settings.Carrier.Trim(),
                    TrackingNumber = string.IsNullOrWhiteSpace(settings.TrackingNumber) ? null : settings.TrackingNumber.Trim(),
                    TrackingUrl = string.IsNullOrWhiteSpace(settings.TrackingUrl) ? null : settings.TrackingUrl.Trim()
                },
                cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to update shipment {shipmentId}.");
            }

            var shipment = result.ResultObject;
            context.LogInfo($"Updated shipment {shipmentId} to status '{shipment.Status}'.");
            return Success(new UpdateShipmentStatusActionOutput
            {
                ShipmentId = shipment.Id,
                OrderId = shipment.OrderId,
                Status = shipment.Status.ToString(),
                Carrier = shipment.Carrier,
                TrackingNumber = shipment.TrackingNumber,
                TrackingUrl = shipment.TrackingUrl
            });
        }, cancellationToken);
    }
}
