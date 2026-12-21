using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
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
    IDocumentTemplateService documentTemplateService,
    IOrderDocumentRenderer? orderDocumentRenderer = null,
    DocumentTemplateFactory? documentTemplateFactory = null,
    IOrderExportRenderer? orderExportRenderer = null) : MerchelloApiControllerBase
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

    [HttpGet("document-templates/tokens")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<DocumentTemplateTokenDto>>(StatusCodes.Status200OK)]
    public List<DocumentTemplateTokenDto> GetDocumentTemplateTokens() =>
        DocumentTemplateTokenCatalog.GetPrintTokens().ToList();

    [HttpGet("document-templates/csv-columns")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<string>>(StatusCodes.Status200OK)]
    public List<string> GetDocumentTemplateCsvColumns() =>
        DocumentTemplateTokenCatalog.StandardCsvColumns.ToList();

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
            PdfSettings = MapFromDto(dto.PdfSettings),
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
            PdfSettings = MapFromDto(dto.PdfSettings),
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

    [HttpPost("document-templates/{alias}/reset")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<DocumentTemplateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResetBuiltInDocumentTemplate(string alias, CancellationToken ct = default)
    {
        var result = await documentTemplateService.ResetBuiltInAsync(alias, ct);
        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Unable to reset document template.");
        }

        return Ok(MapToDto(result.ResultObject));
    }

    [HttpPost("document-templates/preview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> PreviewDocumentTemplate(
        [FromBody] PreviewDocumentTemplateDto dto,
        CancellationToken ct = default)
    {
        var pdfSettings = MapFromDto(dto.PdfSettings);
        var validationErrors = new List<string>();
        if (!DocumentTemplateService.ValidateTemplateFields(
                dto.TemplateType,
                dto.OutputFormat,
                dto.ViewPath,
                dto.TemplateContent,
                pdfSettings,
                validationErrors.Add))
        {
            return BadRequest(validationErrors[0]);
        }

        var factory = documentTemplateFactory ?? new DocumentTemplateFactory();
        var draft = factory.Create(
            alias: string.IsNullOrWhiteSpace(dto.Alias) ? DocumentTemplateService.InvoicePdfAlias : dto.Alias.Trim().ToLowerInvariant(),
            name: string.IsNullOrWhiteSpace(dto.Name) ? "Document Preview" : dto.Name.Trim(),
            templateType: dto.TemplateType,
            entityType: dto.EntityType,
            outputFormat: dto.OutputFormat,
            viewPath: string.IsNullOrWhiteSpace(dto.ViewPath) ? null : dto.ViewPath.Trim(),
            templateContent: string.IsNullOrWhiteSpace(dto.TemplateContent) ? null : dto.TemplateContent,
            isEnabled: true,
            pdfSettings: DocumentTemplateService.NormalizePdfSettings(pdfSettings));
        draft.Id = Guid.Empty;

        RenderedDocumentResult? rendered;
        try
        {
            if (dto.TemplateType == DocumentTemplateType.Export)
            {
                if (dto.OutputFormat != DocumentOutputFormat.Csv || orderExportRenderer == null)
                {
                    return BadRequest("Live preview is only supported for Print and CSV Export templates.");
                }

                rendered = await orderExportRenderer.RenderSamplePreviewAsync(draft, ct);
            }
            else
            {
                if (orderDocumentRenderer == null)
                {
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order document renderer is not registered.");
                }

                rendered = await orderDocumentRenderer.RenderSamplePreviewAsync(draft, dto.HidePrices, ct);
            }
        }
        catch (FileNotFoundException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (InvalidOperationException ex) when (!string.IsNullOrWhiteSpace(dto.ViewPath))
        {
            return BadRequest(ex.Message);
        }

        if (rendered == null)
        {
            return BadRequest("Unable to render document preview.");
        }

        if (Response != null)
        {
            Response.Headers.CacheControl = "private, no-store";
        }
        return File(rendered.Content, rendered.ContentType, rendered.FileName);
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
        var isBuiltInAlias = DocumentTemplateService.IsBuiltInAlias(template.Alias);
        var isVirtualBuiltIn = DocumentTemplateService.IsBuiltInId(template.Id);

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
            PdfSettings = MapToDto(template.PdfSettings),
            IsBuiltIn = isVirtualBuiltIn || isBuiltInAlias,
            IsCustomized = isBuiltInAlias && !isVirtualBuiltIn,
            IsDefault = template.IsDefault,
            IsEnabled = template.IsEnabled,
            SortOrder = template.SortOrder,
            DateCreated = template.DateCreated,
            DateUpdated = template.DateUpdated
        };
    }

    private static DocumentTemplatePdfSettingsDto? MapToDto(DocumentTemplatePdfSettings? settings)
    {
        if (settings == null) return null;
        return new DocumentTemplatePdfSettingsDto
        {
            PaperSize = settings.PaperSize,
            ShowLogo = settings.ShowLogo,
            LogoMediaKey = settings.LogoMediaKey,
            DocumentTitle = settings.DocumentTitle,
            CustomHeaderText = settings.CustomHeaderText,
            TaxRegistrationNumber = settings.TaxRegistrationNumber,
            ShowTaxRegistrationNumber = settings.ShowTaxRegistrationNumber,
            ShowStatusStamp = settings.ShowStatusStamp,
            BankDetails = settings.BankDetails,
            CustomFooterText = settings.CustomFooterText,
            AccentColorHex = settings.AccentColorHex,
            ShowSkuColumn = settings.ShowSkuColumn,
            ShowQuantityColumn = settings.ShowQuantityColumn,
            ShowUnitPriceColumn = settings.ShowUnitPriceColumn,
            ShowLineTotalColumn = settings.ShowLineTotalColumn,
            ShowTaxColumn = settings.ShowTaxColumn,
            ShowAddresses = settings.ShowAddresses,
            ShowOrderMeta = settings.ShowOrderMeta,
            ShowTotals = settings.ShowTotals
        };
    }

    private static DocumentTemplatePdfSettings? MapFromDto(DocumentTemplatePdfSettingsDto? dto)
    {
        if (dto == null) return null;
        return new DocumentTemplatePdfSettings
        {
            PaperSize = dto.PaperSize,
            ShowLogo = dto.ShowLogo,
            LogoMediaKey = dto.LogoMediaKey,
            DocumentTitle = dto.DocumentTitle,
            CustomHeaderText = dto.CustomHeaderText,
            TaxRegistrationNumber = dto.TaxRegistrationNumber,
            ShowTaxRegistrationNumber = dto.ShowTaxRegistrationNumber,
            ShowStatusStamp = dto.ShowStatusStamp,
            BankDetails = dto.BankDetails,
            CustomFooterText = dto.CustomFooterText,
            AccentColorHex = dto.AccentColorHex,
            ShowSkuColumn = dto.ShowSkuColumn,
            ShowQuantityColumn = dto.ShowQuantityColumn,
            ShowUnitPriceColumn = dto.ShowUnitPriceColumn,
            ShowLineTotalColumn = dto.ShowLineTotalColumn,
            ShowTaxColumn = dto.ShowTaxColumn,
            ShowAddresses = dto.ShowAddresses,
            ShowOrderMeta = dto.ShowOrderMeta,
            ShowTotals = dto.ShowTotals
        };
    }
}
