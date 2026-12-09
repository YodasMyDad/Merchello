using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class DocumentTemplatesApiController(
    IDocumentTemplateService documentTemplateService) : MerchelloApiControllerBase
{
    [HttpGet("document-templates")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<DocumentTemplateDto>>(StatusCodes.Status200OK)]
    public async Task<List<DocumentTemplateDto>> GetDocumentTemplates(
        [FromQuery] DocumentTemplateType? templateType = null,
        CancellationToken ct = default)
    {
        var templates = await documentTemplateService.GetAllAsync(templateType, ct);
        return templates.Select(MapToDto).ToList();
    }

    [HttpGet("document-templates/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<DocumentTemplateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDocumentTemplate(Guid id, CancellationToken ct = default)
    {
        var template = await documentTemplateService.GetByIdAsync(id, ct);
        return template == null ? NotFound() : Ok(MapToDto(template));
    }

    [HttpPost("document-templates")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<DocumentTemplateDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateDocumentTemplate(
        [FromBody] CreateDocumentTemplateDto dto,
        CancellationToken ct = default)
    {
        var result = await documentTemplateService.CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = dto.Alias,
            Name = dto.Name,
            Description = dto.Description,
            TemplateType = dto.TemplateType,
            EntityType = dto.EntityType,
            OutputFormat = dto.OutputFormat,
            ViewPath = dto.ViewPath,
            TemplateContent = dto.TemplateContent,
            IsDefault = dto.IsDefault,
            IsEnabled = dto.IsEnabled,
            SortOrder = dto.SortOrder
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Unable to create document template.");
        }

        var mapped = MapToDto(result.ResultObject);
        return Created($"/umbraco/api/v1/document-templates/{mapped.Id}", mapped);
    }

    [HttpPut("document-templates/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<DocumentTemplateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateDocumentTemplate(
        Guid id,
        [FromBody] UpdateDocumentTemplateDto dto,
        CancellationToken ct = default)
    {
        var result = await documentTemplateService.UpdateAsync(new UpdateDocumentTemplateParameters
        {
            Id = id,
            Alias = dto.Alias,
            Name = dto.Name,
            Description = dto.Description,
            TemplateType = dto.TemplateType,
            EntityType = dto.EntityType,
            OutputFormat = dto.OutputFormat,
            ViewPath = dto.ViewPath,
            TemplateContent = dto.TemplateContent,
            IsDefault = dto.IsDefault,
            IsEnabled = dto.IsEnabled,
            SortOrder = dto.SortOrder
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Unable to update document template.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        return Ok(MapToDto(result.ResultObject));
    }

    [HttpDelete("document-templates/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteDocumentTemplate(Guid id, CancellationToken ct = default)
    {
        var result = await documentTemplateService.DeleteAsync(id, ct);
        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Document template not found.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        return NoContent();
    }

    private static DocumentTemplateDto MapToDto(DocumentTemplate template)
    {
        return new DocumentTemplateDto
        {
            Id = template.Id,
            Alias = template.Alias,
            Name = template.Name,
            Description = template.Description,
            TemplateType = template.TemplateType,
            EntityType = template.EntityType,
            OutputFormat = template.OutputFormat,
            ViewPath = template.ViewPath,
            TemplateContent = template.TemplateContent,
            IsBuiltIn = DocumentTemplateService.IsBuiltInId(template.Id),
            IsDefault = template.IsDefault,
            IsEnabled = template.IsEnabled,
            SortOrder = template.SortOrder,
            DateCreated = template.DateCreated,
            DateUpdated = template.DateUpdated
        };
    }
}
