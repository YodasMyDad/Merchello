using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class CustomOrderStatusesApiController(
    ICustomOrderStatusService customOrderStatusService) : MerchelloApiControllerBase
{
    [HttpGet("custom-order-statuses")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<CustomOrderStatusDto>>(StatusCodes.Status200OK)]
    public async Task<List<CustomOrderStatusDto>> GetCustomOrderStatuses(CancellationToken ct = default)
    {
        var statuses = await customOrderStatusService.GetAllAsync(ct);
        return statuses.Select(MapToDto).ToList();
    }

    [HttpGet("custom-order-statuses/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<CustomOrderStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCustomOrderStatus(Guid id, CancellationToken ct = default)
    {
        var status = await customOrderStatusService.GetByIdAsync(id, ct);
        return status == null ? NotFound() : Ok(MapToDto(status));
    }

    [HttpPost("custom-order-statuses")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<CustomOrderStatusDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateCustomOrderStatus(
        [FromBody] CreateCustomOrderStatusDto dto,
        CancellationToken ct = default)
    {
        var result = await customOrderStatusService.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = dto.Alias,
            Name = dto.Name,
            ColorHex = dto.ColorHex,
            MappedOrderStatus = dto.MappedOrderStatus,
            SortOrder = dto.SortOrder,
            IsActive = dto.IsActive,
            TriggerEmailTopic = dto.TriggerEmailTopic,
            TriggerWebhookTopic = dto.TriggerWebhookTopic
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Unable to create custom order status.");
        }

        var mapped = MapToDto(result.ResultObject);
        return Created($"/umbraco/api/v1/custom-order-statuses/{mapped.Id}", mapped);
    }

    [HttpPut("custom-order-statuses/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<CustomOrderStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateCustomOrderStatus(
        Guid id,
        [FromBody] UpdateCustomOrderStatusDto dto,
        CancellationToken ct = default)
    {
        var result = await customOrderStatusService.UpdateAsync(new UpdateCustomOrderStatusParameters
        {
            Id = id,
            Alias = dto.Alias,
            Name = dto.Name,
            ColorHex = dto.ColorHex,
            MappedOrderStatus = dto.MappedOrderStatus,
            SortOrder = dto.SortOrder,
            IsActive = dto.IsActive,
            TriggerEmailTopic = dto.TriggerEmailTopic,
            TriggerWebhookTopic = dto.TriggerWebhookTopic
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Unable to update custom order status.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        return Ok(MapToDto(result.ResultObject));
    }

    [HttpPut("custom-order-statuses/reorder")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ReorderCustomOrderStatuses(
        [FromBody] ReorderCustomOrderStatusesDto dto,
        CancellationToken ct = default)
    {
        var result = await customOrderStatusService.ReorderAsync(dto.OrderedIds ?? [], ct);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Unable to reorder custom order statuses.");
        }

        return NoContent();
    }

    [HttpDelete("custom-order-statuses/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteCustomOrderStatus(Guid id, CancellationToken ct = default)
    {
        var result = await customOrderStatusService.DeleteAsync(id, ct);
        if (!result.Success)
        {
            return NotFound(result.Messages.FirstOrDefault()?.Message ?? "Custom order status not found.");
        }

        return NoContent();
    }

    [HttpPut("orders/{orderId:guid}/custom-status")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<CustomOrderStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AssignCustomOrderStatus(
        Guid orderId,
        [FromBody] AssignCustomOrderStatusDto dto,
        CancellationToken ct = default)
    {
        var result = await customOrderStatusService.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = orderId,
            CustomOrderStatusId = dto.CustomOrderStatusId,
            CustomOrderStatusAlias = dto.CustomOrderStatusAlias,
            Reason = dto.Reason,
            SyncMappedOrderStatus = dto.SyncMappedOrderStatus,
            ExpectedOrderStatus = dto.ExpectedOrderStatus
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Unable to assign custom order status.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        if (result.ResultObject.CustomOrderStatus is not { } assigned)
        {
            return NoContent();
        }

        var response = MapToDto(assigned);
        if (dto.SyncMappedOrderStatus)
        {
            response.OrderStayedOnHold = result.ResultObject.IsHeldDespiteCustomStatus();
        }

        return Ok(response);
    }

    private static CustomOrderStatusDto MapToDto(CustomOrderStatus status)
    {
        return new CustomOrderStatusDto
        {
            Id = status.Id,
            Alias = status.Alias,
            Name = status.Name,
            ColorHex = status.ColorHex,
            MappedOrderStatus = status.MappedOrderStatus,
            MappedOrderStatusLabel = status.MappedOrderStatus.ToLabel(),
            SortOrder = status.SortOrder,
            IsActive = status.IsActive,
            TriggerEmailTopic = status.TriggerEmailTopic,
            TriggerWebhookTopic = status.TriggerWebhookTopic,
            DateCreated = status.DateCreated,
            DateUpdated = status.DateUpdated
        };
    }
}
