using Merchello.Core.ProductSync;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Merchello.Filters;

/// <summary>
/// Sizes the request-body and multipart limits of a product-sync CSV upload from the configured
/// <see cref="ProductSyncSettings.MaxCsvBytes"/> (<c>Merchello:ProductSync:MaxCsvBytes</c>) plus a fixed allowance for
/// multipart framing, so raising that setting is honoured instead of being capped by a hard-coded request limit.
/// Runs as a resource filter: after authorization and before model binding reads the form.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class ProductSyncUploadLimitsAttribute : Attribute, IResourceFilter
{
    /// <summary>
    /// Allowance for multipart boundaries, part headers and the small non-file form fields sent with the CSV.
    /// </summary>
    internal const long MultipartOverheadBytes = 1024 * 1024;

    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var httpContext = context.HttpContext;
        var maxCsvBytes = httpContext.RequestServices.GetService<IOptions<ProductSyncSettings>>()?.Value.MaxCsvBytes
            ?? new ProductSyncSettings().MaxCsvBytes;
        var uploadLimit = Math.Max(0, maxCsvBytes) + MultipartOverheadBytes;

        var maxRequestBodySizeFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxRequestBodySizeFeature is { IsReadOnly: false })
        {
            maxRequestBodySizeFeature.MaxRequestBodySize = uploadLimit;
        }

        // Same approach as [RequestFormLimits]: only replace the form feature while the form has not been read yet.
        if (httpContext.Features.Get<IFormFeature>()?.Form == null)
        {
            httpContext.Features.Set<IFormFeature>(new FormFeature(
                httpContext.Request,
                new FormOptions { MultipartBodyLengthLimit = uploadLimit }));
        }
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
