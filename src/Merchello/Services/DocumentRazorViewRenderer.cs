using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Services;

/// <summary>
/// Safely renders optional Razor (.cshtml) print and export templates under
/// <c>~/Views/Merchello/Print/</c> and <c>~/Views/Merchello/Export/</c> using an isolated HttpContext.
/// </summary>
public class DocumentRazorViewRenderer(
    IModelMetadataProvider modelMetadataProvider,
    IServiceProvider serviceProvider) : IDocumentRazorViewRenderer
{
    private static readonly ITempDataProvider InMemoryTempData = new NoopTempDataProvider();

    public bool IsAllowedViewPath(string viewPath) => DocumentTemplateService.IsSafeTemplatePath(viewPath);

    public async Task<string> RenderAsync(string viewPath, object model, CancellationToken ct = default)
    {
        if (!IsAllowedViewPath(viewPath))
        {
            throw new InvalidOperationException($"Document template path '{viewPath}' is outside allowed locations.");
        }

        var normalized = viewPath.Trim().StartsWith("~/", StringComparison.Ordinal)
            ? viewPath.Trim()[1..]
            : viewPath.Trim();

        var httpContext = new DefaultHttpContext { RequestServices = serviceProvider };
        var razorViewEngine = httpContext.RequestServices.GetRequiredService<IRazorViewEngine>();
        var viewResult = razorViewEngine.GetView(null, normalized, isMainPage: false);

        if (!viewResult.Success || viewResult.View == null)
        {
            throw new FileNotFoundException($"Document template view not found: '{viewPath}'.");
        }

        var viewData = new ViewDataDictionary(modelMetadataProvider, new ModelStateDictionary())
        {
            Model = model
        };

        var tempData = new TempDataDictionary(httpContext, InMemoryTempData);
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());

        await using var writer = new StringWriter();
        var viewContext = new ViewContext(
            actionContext,
            viewResult.View,
            viewData,
            tempData,
            writer,
            new HtmlHelperOptions());

        await viewResult.View.RenderAsync(viewContext);
        return writer.ToString();
    }

    private sealed class NoopTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
