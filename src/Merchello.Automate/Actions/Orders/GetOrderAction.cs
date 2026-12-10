using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.StepTypes;

namespace Merchello.Automate.Actions.Orders;

[Action(
    MerchelloAutomateConstants.ActionAliases.GetOrder,
    "Get Order",
    Description = "Retrieves details and line items for a Merchello fulfilment order by ID.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-shopping-basket-alt-2",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class GetOrderAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<GetOrderActionSettings, GetOrderActionOutput>(infrastructure, serviceScopeFactory)
{
    public override IReadOnlyList<StepOutcome> GetOutcomes() =>
    [
        new(MerchelloAutomateConstants.Outcomes.Found, "Found") { IsDefault = true },
        new(MerchelloAutomateConstants.Outcomes.NotFound, "Not Found")
    ];

    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<GetOrderActionSettings>();
        if (!TryParseRequiredGuid(settings.OrderId, nameof(settings.OrderId), out var orderId, out var validationError))
        {
            return validationError!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOrderStoreScopeAsync(scope.ServiceProvider, context, orderId, async () =>
        {
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
            var warehouseService = scope.ServiceProvider.GetService<IWarehouseService>();

            var order = await invoiceService.GetOrderWithDetailsAsync(orderId, cancellationToken);
            if (order is null)
            {
                context.LogInfo($"Order {orderId} was not found.");
                return SuccessWithOutcome(
                    MerchelloAutomateConstants.Outcomes.NotFound,
                    new GetOrderActionOutput { Found = false, OrderId = orderId });
            }

            string? warehouseName = null;
            if (warehouseService is not null && order.WarehouseId != Guid.Empty)
            {
                var warehouse = await warehouseService.GetWarehouseByIdAsync(order.WarehouseId, cancellationToken);
                warehouseName = warehouse?.Name;
            }

            var lineItems = (order.LineItems ?? [])
                .Select(li => new AutomateOrderLineItem
                {
                    LineItemId = li.Id,
                    ProductId = li.ProductId,
                    Sku = li.Sku,
                    Name = li.Name,
                    LineItemType = li.LineItemType.ToString(),
                    Quantity = li.Quantity,
                    Amount = li.Amount,
                    AmountInStoreCurrency = li.AmountInStoreCurrency
                })
                .ToList();

            var output = new GetOrderActionOutput
            {
                Found = true,
                OrderId = order.Id,
                InvoiceId = order.InvoiceId,
                InvoiceNumber = order.Invoice?.InvoiceNumber ?? string.Empty,
                WarehouseId = order.WarehouseId,
                WarehouseName = warehouseName,
                Status = order.Status.ToString(),
                ShippingProviderKey = order.ShippingProviderKey,
                ShippingServiceCode = order.ShippingServiceCode,
                ShippingServiceName = order.ShippingServiceName,
                ShippingCost = order.ShippingCost,
                ShippingCostInStoreCurrency = order.ShippingCostInStoreCurrency,
                FulfilmentProviderReference = order.FulfilmentProviderReference,
                FulfilmentRetryCount = order.FulfilmentRetryCount,
                ShipmentCount = order.Shipments?.Count ?? 0,
                LineItems = lineItems,
                DateCreatedUtc = order.DateCreated
            };

            context.LogInfo($"Loaded order {order.Id} (status: {output.Status}, line items: {lineItems.Count}).");
            return SuccessWithOutcome(MerchelloAutomateConstants.Outcomes.Found, output);
        }, cancellationToken);
    }
}
