namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Renders optional Razor (.cshtml) print or export templates strictly contained under
/// <c>~/Views/Merchello/Print/</c> and <c>~/Views/Merchello/Export/</c>.
/// </summary>
public interface IDocumentRazorViewRenderer
{
    Task<string> RenderAsync(string viewPath, object model, CancellationToken ct = default);

    bool IsAllowedViewPath(string viewPath);
}
