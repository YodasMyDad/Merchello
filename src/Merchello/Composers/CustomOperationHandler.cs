using Asp.Versioning;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Api.Common.OpenApi;

namespace Merchello.Composers;

/// <summary>
/// Generates collision-free OpenAPI operation IDs for Merchello API controllers
/// using Umbraco's standard route-and-verb operation ID convention.
/// </summary>
public class CustomOperationHandler(IOptions<ApiVersioningOptions> apiVersioningOptions)
    : OperationIdHandler(apiVersioningOptions)
{
    protected override bool CanHandle(ApiDescription apiDescription, ControllerActionDescriptor controllerActionDescriptor)
    {
        return controllerActionDescriptor.ControllerTypeInfo.Namespace?.StartsWith(
            "Merchello.Controllers",
            comparisonType: StringComparison.InvariantCultureIgnoreCase) is true;
    }

    public override string Handle(ApiDescription apiDescription)
        => UmbracoOperationId(apiDescription);
}
