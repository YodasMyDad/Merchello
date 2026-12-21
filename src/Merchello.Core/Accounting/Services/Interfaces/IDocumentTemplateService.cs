using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Manages built-in and merchant-defined print and export document templates.
/// </summary>
public interface IDocumentTemplateService
{
    Task<List<DocumentTemplate>> GetAllAsync(DocumentTemplateType? templateType = null, CancellationToken ct = default);

    Task<DocumentTemplate?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<DocumentTemplate?> GetByAliasAsync(string alias, CancellationToken ct = default);

    Task<CrudResult<DocumentTemplate>> CreateAsync(CreateDocumentTemplateParameters parameters, CancellationToken ct = default);

    Task<CrudResult<DocumentTemplate>> UpdateAsync(UpdateDocumentTemplateParameters parameters, CancellationToken ct = default);

    Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Resets a customized built-in document template back to its factory defaults by removing the store override row.
    /// </summary>
    Task<CrudResult<DocumentTemplate>> ResetBuiltInAsync(string alias, CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<DocumentTemplate>());
}
