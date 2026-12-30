using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Dtos;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// API controller for webhook management.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class WebhooksApiController(
    IWebhookService webhookService,
    IWebhookTopicRegistry topicRegistry,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null) : MerchelloApiControllerBase
{
    #region Subscriptions

    /// <summary>
    /// Get all webhook subscriptions with optional filtering.
    /// </summary>
    [HttpGet("webhooks")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<WebhookSubscriptionPageDto>(StatusCodes.Status200OK)]
    public async Task<WebhookSubscriptionPageDto> GetSubscriptions(
        [FromQuery] string? topic,
        [FromQuery] bool? isActive,
        [FromQuery] string? searchTerm,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDirection = null,
        CancellationToken ct = default)
    {
        var clampedPage = Math.Max(1, page);
        var clampedPageSize = Math.Clamp(pageSize, 1, 200);

        var result = await webhookService.QuerySubscriptionsAsync(new WebhookSubscriptionQueryParameters
        {
            Topic = topic,
            IsActive = isActive,
            SearchTerm = searchTerm,
            Page = clampedPage,
            PageSize = clampedPageSize,
            SortBy = sortBy,
            SortDirection = sortDirection
        }, ct);

        var items = result.Items.Select(s => MapToDto(s));
        return new WebhookSubscriptionPageDto(items, result.TotalItems, result.PageIndex, clampedPageSize);
    }

    /// <summary>
    /// Get a webhook subscription by ID.
    /// </summary>
    [HttpGet("webhooks/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<WebhookSubscriptionDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSubscription(Guid id, CancellationToken ct)
    {
        var subscription = await webhookService.GetSubscriptionAsync(id, ct);
        if (subscription == null)
        {
            return NotFound();
        }

        var deliveries = await webhookService.GetRecentDeliveriesAsync(id, 10, ct);
        return Ok(MapToDetailDto(subscription, deliveries));
    }

    /// <summary>
    /// Create a new webhook subscription.
    /// </summary>
    [HttpPost("webhooks")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<WebhookSubscriptionDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateSubscription(
        [FromBody] CreateWebhookSubscriptionDto dto,
        CancellationToken ct)
    {
        var result = await webhookService.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = dto.Name,
            Topic = dto.Topic,
            TargetUrl = dto.TargetUrl,
            AuthType = dto.AuthType,
            AuthHeaderName = dto.AuthHeaderName,
            AuthHeaderValue = dto.AuthHeaderValue,
            TimeoutSeconds = dto.TimeoutSeconds,
            FilterExpression = dto.FilterExpression,
            Headers = dto.Headers ?? []
        }, ct);

        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to create webhook subscription.");
        }

        var subscriptionDto = MapToDto(result.ResultObject!);
        subscriptionDto.Secret = result.ResultObject!.Secret;
        return Created($"/umbraco/api/v1/webhooks/{result.ResultObject!.Id}", subscriptionDto);
    }

    /// <summary>
    /// Update an existing webhook subscription.
    /// </summary>
    [HttpPut("webhooks/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<WebhookSubscriptionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateSubscription(
        Guid id,
        [FromBody] UpdateWebhookSubscriptionDto dto,
        CancellationToken ct)
    {
        var result = await webhookService.UpdateSubscriptionAsync(new UpdateWebhookSubscriptionParameters
        {
            Id = id,
            Name = dto.Name,
            TargetUrl = dto.TargetUrl,
            IsActive = dto.IsActive,
            AuthType = dto.AuthType,
            AuthHeaderName = dto.AuthHeaderName,
            AuthHeaderValue = dto.AuthHeaderValue,
            TimeoutSeconds = dto.TimeoutSeconds,
            FilterExpression = dto.FilterExpression,
            Headers = dto.Headers
        }, ct);

        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to update webhook subscription.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        return Ok(MapToDto(result.ResultObject!));
    }

    /// <summary>
    /// Delete a webhook subscription.
    /// </summary>
    [HttpDelete("webhooks/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteSubscription(Guid id, CancellationToken ct)
    {
        var deleted = await webhookService.DeleteSubscriptionAsync(id, ct);
        return deleted ? NoContent() : NotFound();
    }

    /// <summary>
    /// Send a test webhook to a subscription.
    /// </summary>
    [HttpPost("webhooks/{id:guid}/test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<OutboundDeliveryResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SendTest(Guid id, CancellationToken ct)
    {
        var subscription = await webhookService.GetSubscriptionAsync(id, ct);
        if (subscription == null)
        {
            return NotFound();
        }

        var result = await webhookService.SendTestAsync(id, ct);
        return Ok(new OutboundDeliveryResultDto
        {
            Success = result.Success,
            StatusCode = result.StatusCode,
            ResponseBody = result.ResponseBody,
            ErrorMessage = result.ErrorMessage,
            DurationMs = result.DurationMs,
            DeliveryId = result.DeliveryId
        });
    }

    /// <summary>
    /// Regenerate the secret for a subscription.
    /// </summary>
    [HttpPost("webhooks/{id:guid}/regenerate-secret")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<object>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RegenerateSecret(Guid id, CancellationToken ct)
    {
        var subscription = await webhookService.GetSubscriptionAsync(id, ct);
        if (subscription == null)
        {
            return NotFound();
        }

        var newSecret = await webhookService.RegenerateSecretAsync(id, ct);
        if (newSecret == null)
        {
            return NotFound();
        }

        return Ok(new { secret = newSecret });
    }

    #endregion

    #region Topics

    /// <summary>
    /// Get all available webhook topics.
    /// </summary>
    [HttpGet("webhooks/topics")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<List<WebhookTopicDto>>(StatusCodes.Status200OK)]
    public Task<List<WebhookTopicDto>> GetTopics(CancellationToken ct)
    {
        var topics = topicRegistry.GetAllTopics()
            .Select(t => new WebhookTopicDto
            {
                Key = t.Key,
                DisplayName = t.DisplayName,
                Description = t.Description,
                Category = t.Category,
                SamplePayload = t.SamplePayload
            })
            .OrderBy(t => t.Category)
            .ThenBy(t => t.DisplayName)
            .ToList();

        return Task.FromResult(topics);
    }

    /// <summary>
    /// Get webhook topics grouped by category.
    /// </summary>
    [HttpGet("webhooks/topics/by-category")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<List<WebhookTopicCategoryDto>>(StatusCodes.Status200OK)]
    public async Task<List<WebhookTopicCategoryDto>> GetTopicsByCategory(CancellationToken ct)
    {
        var categories = await webhookService.GetTopicsByCategoryAsync(ct);
        return categories.ToList();
    }

    #endregion

    #region Deliveries

    /// <summary>
    /// Get deliveries for a subscription.
    /// </summary>
    [HttpGet("webhooks/{id:guid}/deliveries")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<OutboundDeliveryPageDto>(StatusCodes.Status200OK)]
    public async Task<OutboundDeliveryPageDto> GetDeliveries(
        Guid id,
        [FromQuery] OutboundDeliveryStatus? status,
        [FromQuery] List<OutboundDeliveryStatus>? statuses,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        var effectiveStatuses = statuses is { Count: > 0 }
            ? statuses
            : status.HasValue
                ? [status.Value]
                : null;

        var clampedPage = Math.Max(1, page);
        var clampedPageSize = Math.Clamp(pageSize, 1, 200);

        var result = await webhookService.QueryDeliveriesAsync(new OutboundDeliveryQueryParameters
        {
            ConfigurationId = id,
            DeliveryType = OutboundDeliveryType.Webhook,
            Status = status,
            Statuses = effectiveStatuses,
            Page = clampedPage,
            PageSize = clampedPageSize
        }, ct);

        var items = result.Items.Select(d => MapToDto(d));
        return new OutboundDeliveryPageDto(items, result.TotalItems, result.PageIndex, clampedPageSize);
    }

    /// <summary>
    /// Get a delivery by ID. What was sent and answered needs <c>Merchello.Customers.Read</c>: an order names its customer.
    /// </summary>
    [HttpGet("webhooks/deliveries/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<OutboundDeliveryDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDelivery(Guid id, CancellationToken ct)
    {
        var delivery = await webhookService.GetDeliveryAsync(id, ct);
        if (delivery == null || delivery.DeliveryType != OutboundDeliveryType.Webhook)
        {
            return NotFound();
        }

        var detail = MapToDetailDto(delivery);
        if (!currentUserPermissionService.CanViewCustomers())
        {
            detail.RequestBody = CustomerDataMask.Text(detail.RequestBody);
            detail.ResponseBody = CustomerDataMask.Text(detail.ResponseBody);
            detail.IsCustomerDataHidden = true;
        }

        return Ok(detail);
    }

    /// <summary>
    /// Retry a failed delivery.
    /// </summary>
    [HttpPost("webhooks/deliveries/{id:guid}/retry")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RetryDelivery(Guid id, CancellationToken ct)
    {
        var delivery = await webhookService.GetDeliveryAsync(id, ct);
        if (delivery == null || delivery.DeliveryType != OutboundDeliveryType.Webhook)
        {
            return NotFound();
        }

        if (delivery.Status == OutboundDeliveryStatus.Sending)
        {
            return Conflict("Delivery is currently in progress.");
        }

        if (ErasedDelivery.IsErased(delivery))
        {
            return Conflict($"Cannot retry this delivery. {ErasedDelivery.Reason}");
        }

        await webhookService.RetryDeliveryAsync(id, ct);
        return Ok();
    }

    #endregion

    #region Statistics

    /// <summary>
    /// Get webhook delivery statistics.
    /// </summary>
    [HttpGet("webhooks/stats")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<WebhookStatsDto>(StatusCodes.Status200OK)]
    public async Task<WebhookStatsDto> GetStats(
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        CancellationToken ct)
    {
        return await webhookService.GetStatsAsync(from, to, ct);
    }

    #endregion

    #region Utilities

    /// <summary>
    /// Ping a URL to test connectivity.
    /// </summary>
    [HttpPost("webhooks/ping")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<OutboundDeliveryResultDto>(StatusCodes.Status200OK)]
    public async Task<OutboundDeliveryResultDto> Ping([FromBody] PingWebhookDto dto, CancellationToken ct)
    {
        var result = await webhookService.PingAsync(dto.Url, ct);
        return new OutboundDeliveryResultDto
        {
            Success = result.Success,
            StatusCode = result.StatusCode,
            ResponseBody = result.ResponseBody,
            ErrorMessage = result.ErrorMessage,
            DurationMs = result.DurationMs
        };
    }

    #endregion

    #region Mapping

    private WebhookSubscriptionDto MapToDto(WebhookSubscription subscription)
    {
        var topic = topicRegistry.GetTopic(subscription.Topic);
        return new WebhookSubscriptionDto
        {
            Id = subscription.Id,
            Name = subscription.Name,
            Topic = subscription.Topic,
            TopicDisplayName = topic?.DisplayName ?? subscription.Topic,
            TargetUrl = subscription.TargetUrl,
            IsActive = subscription.IsActive,
            AuthType = subscription.AuthType,
            AuthTypeDisplay = GetAuthTypeDisplay(subscription.AuthType),
            SuccessCount = subscription.SuccessCount,
            FailureCount = subscription.FailureCount,
            LastTriggeredUtc = subscription.LastTriggeredUtc,
            LastSuccessUtc = subscription.LastSuccessUtc,
            LastErrorMessage = subscription.LastErrorMessage,
            ConsecutiveFailures = subscription.ConsecutiveFailures,
            AutoDisabledAtUtc = subscription.AutoDisabledAtUtc,
            AutoDisabledReason = subscription.AutoDisabledReason,
            IsAutoDisabled = !subscription.IsActive && subscription.AutoDisabledAtUtc.HasValue,
            DateCreated = subscription.DateCreated
        };
    }

    private WebhookSubscriptionDetailDto MapToDetailDto(
        WebhookSubscription subscription,
        IEnumerable<OutboundDelivery> deliveries)
    {
        var topic = topicRegistry.GetTopic(subscription.Topic);
        return new WebhookSubscriptionDetailDto
        {
            Id = subscription.Id,
            Name = subscription.Name,
            Topic = subscription.Topic,
            TopicDisplayName = topic?.DisplayName ?? subscription.Topic,
            TargetUrl = subscription.TargetUrl,
            IsActive = subscription.IsActive,
            AuthType = subscription.AuthType,
            AuthTypeDisplay = GetAuthTypeDisplay(subscription.AuthType),
            AuthHeaderName = subscription.AuthHeaderName,
            HasAuthHeaderValue = !string.IsNullOrEmpty(subscription.AuthHeaderValue),
            HasCustomHeaders = subscription.Headers is { Count: > 0 },
            SuccessCount = subscription.SuccessCount,
            FailureCount = subscription.FailureCount,
            LastTriggeredUtc = subscription.LastTriggeredUtc,
            LastSuccessUtc = subscription.LastSuccessUtc,
            LastErrorMessage = subscription.LastErrorMessage,
            ConsecutiveFailures = subscription.ConsecutiveFailures,
            AutoDisabledAtUtc = subscription.AutoDisabledAtUtc,
            AutoDisabledReason = subscription.AutoDisabledReason,
            IsAutoDisabled = !subscription.IsActive && subscription.AutoDisabledAtUtc.HasValue,
            DateCreated = subscription.DateCreated,
            ApiVersion = subscription.ApiVersion,
            TimeoutSeconds = subscription.TimeoutSeconds,
            FilterExpression = subscription.FilterExpression,
            Headers = subscription.Headers is { Count: > 0 }
                ? subscription.Headers.ToDictionary(
                    kvp => kvp.Key,
                    _ => WebhookService.MaskedHeaderValuePlaceholder,
                    StringComparer.OrdinalIgnoreCase)
                : [],
            RecentDeliveries = deliveries.Select(d => MapToDto(d)).ToList()
        };
    }

    private static OutboundDeliveryDto MapToDto(OutboundDelivery delivery) => new()
    {
        Id = delivery.Id,
        DeliveryType = delivery.DeliveryType,
        DeliveryTypeDisplay = GetDeliveryTypeDisplay(delivery.DeliveryType),
        ConfigurationId = delivery.ConfigurationId,
        Topic = delivery.Topic,
        EntityId = delivery.EntityId,
        EntityType = delivery.EntityType,
        Status = delivery.Status,
        StatusDisplay = GetStatusDisplay(delivery.Status),
        StatusCssClass = GetStatusCssClass(delivery.Status),
        ResponseStatusCode = delivery.ResponseStatusCode,
        ErrorMessage = delivery.ErrorMessage,
        DateCreated = delivery.DateCreated,
        DateSent = delivery.DateSent,
        DateCompleted = delivery.DateCompleted,
        NextRetryUtc = delivery.NextRetryUtc,
        DurationMs = delivery.DurationMs,
        AttemptNumber = delivery.AttemptNumber
    };

    private static OutboundDeliveryDetailDto MapToDetailDto(OutboundDelivery delivery) => new()
    {
        Id = delivery.Id,
        DeliveryType = delivery.DeliveryType,
        DeliveryTypeDisplay = GetDeliveryTypeDisplay(delivery.DeliveryType),
        ConfigurationId = delivery.ConfigurationId,
        Topic = delivery.Topic,
        EntityId = delivery.EntityId,
        EntityType = delivery.EntityType,
        Status = delivery.Status,
        StatusDisplay = GetStatusDisplay(delivery.Status),
        StatusCssClass = GetStatusCssClass(delivery.Status),
        ResponseStatusCode = delivery.ResponseStatusCode,
        ErrorMessage = delivery.ErrorMessage,
        DateCreated = delivery.DateCreated,
        DateSent = delivery.DateSent,
        DateCompleted = delivery.DateCompleted,
        NextRetryUtc = delivery.NextRetryUtc,
        DurationMs = delivery.DurationMs,
        AttemptNumber = delivery.AttemptNumber,
        TargetUrl = delivery.TargetUrl,
        RequestBody = delivery.RequestBody,
        RequestHeaders = delivery.RequestHeaders,
        ResponseBody = delivery.ResponseBody,
        ResponseHeaders = delivery.ResponseHeaders,
        EmailRecipients = delivery.EmailRecipients,
        EmailSubject = delivery.EmailSubject,
        EmailFrom = delivery.EmailFrom,
        EmailBody = delivery.EmailBody
    };

    private static string GetAuthTypeDisplay(WebhookAuthType authType) => authType switch
    {
        WebhookAuthType.None => "None",
        WebhookAuthType.HmacSha256 => "HMAC SHA-256",
        WebhookAuthType.HmacSha512 => "HMAC SHA-512",
        WebhookAuthType.BearerToken => "Bearer Token",
        WebhookAuthType.ApiKey => "API Key",
        WebhookAuthType.BasicAuth => "Basic Auth",
        _ => authType.ToString()
    };

    private static string GetStatusDisplay(OutboundDeliveryStatus status) => status switch
    {
        OutboundDeliveryStatus.Pending => "Pending",
        OutboundDeliveryStatus.Sending => "Sending",
        OutboundDeliveryStatus.Succeeded => "Succeeded",
        OutboundDeliveryStatus.Failed => "Failed",
        OutboundDeliveryStatus.Retrying => "Retrying",
        OutboundDeliveryStatus.Abandoned => "Abandoned",
        _ => status.ToString()
    };

    private static string GetStatusCssClass(OutboundDeliveryStatus status)
    {
        return status switch
        {
            OutboundDeliveryStatus.Succeeded => "badge-positive",
            OutboundDeliveryStatus.Failed => "badge-danger",
            OutboundDeliveryStatus.Abandoned => "badge-danger",
            OutboundDeliveryStatus.Retrying => "badge-warning",
            _ => "badge-default"
        };
    }

    private static string GetDeliveryTypeDisplay(OutboundDeliveryType type) => type switch
    {
        OutboundDeliveryType.Webhook => "Webhook",
        OutboundDeliveryType.Email => "Email",
        OutboundDeliveryType.UcpWebhook => "UCP order event",
        _ => type.ToString()
    };

    #endregion
}
