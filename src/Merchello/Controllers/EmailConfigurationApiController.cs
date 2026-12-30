using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Email.Dtos;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// API controller for email configuration management.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class EmailConfigurationApiController(
    IEmailConfigurationService configurationService,
    IEmailService emailService,
    IEmailTopicRegistry topicRegistry,
    IEmailStarterPresetsService? starterPresetsService = null,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null) : MerchelloApiControllerBase
{
    /// <summary>
    /// Get all email configurations with optional filtering.
    /// </summary>
    [HttpGet("emails")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<EmailConfigurationPageDto>(StatusCodes.Status200OK)]
    public async Task<EmailConfigurationPageDto> GetConfigurations(
        [FromQuery] string? topic,
        [FromQuery] string? category,
        [FromQuery] bool? enabled,
        [FromQuery] string? searchTerm,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDirection = null,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var result = await configurationService.QueryAsync(new EmailConfigurationQueryParameters
        {
            Topic = topic,
            Category = category,
            Enabled = enabled,
            SearchTerm = searchTerm,
            Page = page,
            PageSize = pageSize,
            SortBy = sortBy,
            SortDirection = sortDirection
        }, ct);

        var items = result.Items.Select(MapToDto);
        return new EmailConfigurationPageDto(items, result.TotalItems, result.PageIndex, pageSize);
    }

    /// <summary>
    /// Get an email configuration by ID.
    /// </summary>
    [HttpGet("emails/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<EmailConfigurationDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetConfiguration(Guid id, CancellationToken ct)
    {
        var config = await configurationService.GetByIdAsync(id, ct);
        if (config == null)
        {
            return NotFound();
        }

        return Ok(MapToDetailDto(config));
    }

    /// <summary>
    /// Create a new email configuration.
    /// </summary>
    [HttpPost("emails")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<EmailConfigurationDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateConfiguration(
        [FromBody] CreateEmailConfigurationDto dto,
        CancellationToken ct)
    {
        var result = await configurationService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = dto.Name,
            Topic = dto.Topic,
            TemplatePath = dto.TemplatePath ?? string.Empty,
            ToExpression = dto.ToExpression,
            SubjectExpression = dto.SubjectExpression,
            Enabled = dto.Enabled,
            CcExpression = dto.CcExpression,
            BccExpression = dto.BccExpression,
            FromExpression = dto.FromExpression,
            ReplyToExpression = dto.ReplyToExpression,
            Description = dto.Description,
            AttachmentAliases = dto.AttachmentAliases,
            UseCustomCopy = dto.UseCustomCopy,
            HeadingExpression = dto.HeadingExpression,
            BodyContent = dto.BodyContent,
            CtaLabelExpression = dto.CtaLabelExpression,
            CtaUrlExpression = dto.CtaUrlExpression,
            FooterCopyExpression = dto.FooterCopyExpression,
            IncludeOrderSummary = dto.IncludeOrderSummary
        }, ct);

        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to create email configuration.");
        }

        var configDto = MapToDto(result.ResultObject!);
        return Created($"/api/v1/emails/{result.ResultObject!.Id}", configDto);
    }

    /// <summary>
    /// Update an existing email configuration.
    /// </summary>
    [HttpPut("emails/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<EmailConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateConfiguration(
        Guid id,
        [FromBody] UpdateEmailConfigurationDto dto,
        CancellationToken ct)
    {
        var result = await configurationService.UpdateAsync(new UpdateEmailConfigurationParameters
        {
            Id = id,
            Name = dto.Name,
            Topic = dto.Topic,
            TemplatePath = dto.TemplatePath ?? string.Empty,
            ToExpression = dto.ToExpression,
            SubjectExpression = dto.SubjectExpression,
            Enabled = dto.Enabled,
            CcExpression = dto.CcExpression,
            BccExpression = dto.BccExpression,
            FromExpression = dto.FromExpression,
            ReplyToExpression = dto.ReplyToExpression,
            Description = dto.Description,
            AttachmentAliases = dto.AttachmentAliases,
            UseCustomCopy = dto.UseCustomCopy,
            HeadingExpression = dto.HeadingExpression,
            BodyContent = dto.BodyContent,
            CtaLabelExpression = dto.CtaLabelExpression,
            CtaUrlExpression = dto.CtaUrlExpression,
            FooterCopyExpression = dto.FooterCopyExpression,
            IncludeOrderSummary = dto.IncludeOrderSummary
        }, ct);

        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to update email configuration.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        return Ok(MapToDto(result.ResultObject!));
    }

    /// <summary>
    /// Delete an email configuration.
    /// </summary>
    [HttpDelete("emails/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteConfiguration(Guid id, CancellationToken ct)
    {
        var deleted = await configurationService.DeleteAsync(id, ct);
        if (!deleted)
        {
            return NotFound();
        }

        return NoContent();
    }

    /// <summary>
    /// Toggle the enabled status of an email configuration.
    /// </summary>
    [HttpPost("emails/{id:guid}/toggle")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<EmailConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ToggleEnabled(Guid id, CancellationToken ct)
    {
        var result = await configurationService.ToggleEnabledAsync(id, ct);
        if (!result.Success)
        {
            return NotFound(result.Messages.FirstOrDefault()?.Message ?? "Email configuration not found.");
        }

        return Ok(MapToDto(result.ResultObject!));
    }

    /// <summary>
    /// Preview an email without sending.
    /// </summary>
    [HttpGet("emails/{id:guid}/preview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<EmailPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Preview(Guid id, CancellationToken ct)
    {
        var config = await configurationService.GetByIdAsync(id, ct);
        if (config == null)
        {
            return NotFound();
        }

        var preview = await emailService.PreviewAsync(id, ct);
        return Ok(preview);
    }

    /// <summary>
    /// Preview an unsaved draft email configuration using sample notification data.
    /// </summary>
    [HttpPost("emails/preview-draft")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<EmailPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> PreviewDraft([FromBody] PreviewEmailDraftDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Topic) || (!dto.UseCustomCopy && string.IsNullOrWhiteSpace(dto.TemplatePath)))
        {
            return BadRequest("Topic and template path are required to preview.");
        }

        var preview = await emailService.PreviewDraftAsync(new PreviewEmailDraftParameters
        {
            Topic = dto.Topic,
            TemplatePath = dto.TemplatePath ?? string.Empty,
            ToExpression = dto.ToExpression,
            SubjectExpression = dto.SubjectExpression,
            CcExpression = dto.CcExpression,
            BccExpression = dto.BccExpression,
            FromExpression = dto.FromExpression,
            ReplyToExpression = dto.ReplyToExpression,
            AttachmentAliases = dto.AttachmentAliases,
            UseCustomCopy = dto.UseCustomCopy,
            HeadingExpression = dto.HeadingExpression,
            BodyContent = dto.BodyContent,
            CtaLabelExpression = dto.CtaLabelExpression,
            CtaUrlExpression = dto.CtaUrlExpression,
            FooterCopyExpression = dto.FooterCopyExpression,
            IncludeOrderSummary = dto.IncludeOrderSummary
        }, ct);

        return Ok(preview);
    }

    /// <summary>
    /// Gets paginated outbound delivery logs for a specific email configuration. Recipients and subjects need
    /// <c>Merchello.Customers.Read</c>.
    /// </summary>
    [HttpGet("emails/{id:guid}/deliveries")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<EmailDeliveryPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDeliveries(
        Guid id,
        [FromQuery] OutboundDeliveryStatus? status = null,
        [FromQuery] List<OutboundDeliveryStatus>? statuses = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        var config = await configurationService.GetByIdAsync(id, ct);
        if (config == null)
        {
            return NotFound();
        }

        var deliveries = await emailService.GetDeliveriesAsync(new EmailDeliveryQueryParameters
        {
            ConfigurationId = id,
            Status = status,
            Statuses = statuses,
            Page = page,
            PageSize = pageSize
        }, ct);

        foreach (var delivery in deliveries.Items)
        {
            HideCustomerData(delivery);
        }

        return Ok(deliveries);
    }

    /// <summary>
    /// Gets detailed information for a single email delivery. Recipients, subject and body need
    /// <c>Merchello.Customers.Read</c>.
    /// </summary>
    [HttpGet("emails/deliveries/{deliveryId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<EmailDeliveryDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDeliveryDetail(Guid deliveryId, CancellationToken ct)
    {
        var detail = await emailService.GetDeliveryDetailAsync(deliveryId, ct);
        if (detail == null)
        {
            return NotFound();
        }

        HideCustomerData(detail);
        return Ok(detail);
    }

    /// <summary>
    /// Manually retries a failed or abandoned email delivery.
    /// </summary>
    [HttpPost("emails/deliveries/{deliveryId:guid}/retry")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<EmailDeliveryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RetryDelivery(Guid deliveryId, CancellationToken ct)
    {
        var result = await emailService.RetryDeliveryAsync(deliveryId, ct);
        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Unable to retry email delivery.";
            if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(message);
            }

            if (message.Contains("currently being sent", StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(message);
            }

            return BadRequest(message);
        }

        if (result.ResultObject != null)
        {
            HideCustomerData(result.ResultObject);
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Gets diagnostic status of Umbraco SMTP configuration.
    /// </summary>
    [HttpGet("emails/smtp-status")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<EmailSmtpStatusDto>(StatusCodes.Status200OK)]
    public EmailSmtpStatusDto GetSmtpStatus() => emailService.GetSmtpStatus();

    /// <summary>
    /// Idempotently creates built-in starter email configurations for core store workflows.
    /// Skips any topic that already has a configuration.
    /// </summary>
    [HttpPost("emails/starter-configs")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<CreateStarterEmailsResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CreateStarterConfigurations(
        [FromBody] CreateStarterEmailsRequestDto? dto,
        CancellationToken ct)
    {
        if (starterPresetsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Starter email presets service is unavailable.");
        }

        var result = await starterPresetsService.CreateStarterConfigurationsAsync(
            enableByDefault: dto?.EnableByDefault ?? false,
            topics: dto?.Topics,
            ct: ct);

        return Ok(result);
    }

    /// <summary>
    /// Send a test email.
    /// </summary>
    [HttpPost("emails/{id:guid}/test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<EmailSendTestResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SendTest(
        Guid id,
        [FromBody] SendTestEmailDto dto,
        CancellationToken ct)
    {
        var config = await configurationService.GetByIdAsync(id, ct);
        if (config == null)
        {
            return NotFound();
        }

        var result = await emailService.SendTestEmailAsync(id, dto.Recipient, ct);
        if (!result.Success)
        {
            return BadRequest(result);
        }

        return Ok(result);
    }

    /// <summary>Status, error and times stay, so the log still helps to find out why an email did not arrive.</summary>
    private void HideCustomerData(EmailDeliveryDto delivery)
    {
        if (currentUserPermissionService.CanViewCustomers())
        {
            return;
        }

        delivery.EmailRecipients = CustomerDataMask.Email(delivery.EmailRecipients);
        delivery.EmailSubject = CustomerDataMask.Text(delivery.EmailSubject);
        delivery.ErrorMessage = CustomerDataMask.EmailsIn(delivery.ErrorMessage);
        if (delivery is EmailDeliveryDetailDto detail)
        {
            detail.Cc = CustomerDataMask.Email(detail.Cc);
            detail.Bcc = CustomerDataMask.Email(detail.Bcc);
            detail.ReplyTo = CustomerDataMask.Email(detail.ReplyTo);
            detail.EmailBody = CustomerDataMask.Text(detail.EmailBody);
            detail.IsBodyRedacted = true;
            detail.IsCustomerDataHidden = true;
        }
    }

    private EmailConfigurationDto MapToDto(EmailConfiguration config)
    {
        var topic = topicRegistry.GetTopic(config.Topic);
        return new EmailConfigurationDto
        {
            Id = config.Id,
            Name = config.Name,
            Topic = config.Topic,
            TopicDisplayName = topic?.DisplayName,
            TopicCategory = topic?.Category,
            Enabled = config.Enabled,
            TemplatePath = config.TemplatePath,
            ToExpression = config.ToExpression,
            SubjectExpression = config.SubjectExpression,
            Description = config.Description,
            DateCreated = config.DateCreated,
            DateModified = config.DateModified,
            TotalSent = config.TotalSent,
            TotalFailed = config.TotalFailed,
            LastSentUtc = config.LastSentUtc,
            AttachmentAliases = config.AttachmentAliases,
            UseCustomCopy = config.UseCustomCopy
        };
    }

    private EmailConfigurationDetailDto MapToDetailDto(EmailConfiguration config)
    {
        var topic = topicRegistry.GetTopic(config.Topic);
        return new EmailConfigurationDetailDto
        {
            Id = config.Id,
            Name = config.Name,
            Topic = config.Topic,
            TopicDisplayName = topic?.DisplayName,
            TopicCategory = topic?.Category,
            Enabled = config.Enabled,
            TemplatePath = config.TemplatePath,
            ToExpression = config.ToExpression,
            SubjectExpression = config.SubjectExpression,
            CcExpression = config.CcExpression,
            BccExpression = config.BccExpression,
            FromExpression = config.FromExpression,
            ReplyToExpression = config.ReplyToExpression,
            Description = config.Description,
            DateCreated = config.DateCreated,
            DateModified = config.DateModified,
            TotalSent = config.TotalSent,
            TotalFailed = config.TotalFailed,
            LastSentUtc = config.LastSentUtc,
            AttachmentAliases = config.AttachmentAliases,
            UseCustomCopy = config.UseCustomCopy,
            HeadingExpression = config.HeadingExpression,
            BodyContent = config.BodyContent,
            CtaLabelExpression = config.CtaLabelExpression,
            CtaUrlExpression = config.CtaUrlExpression,
            FooterCopyExpression = config.FooterCopyExpression,
            IncludeOrderSummary = config.IncludeOrderSummary
        };
    }
}
