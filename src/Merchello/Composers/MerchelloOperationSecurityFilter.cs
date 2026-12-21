using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
using Umbraco.Cms.Api.Management.OpenApi;

namespace Merchello.Composers;

public class MerchelloOperationSecurityFilter : BackOfficeSecurityRequirementsOperationFilterBase, IOperationFilter
{
    protected override string ApiName => Core.Constants.ApiName;

    public new void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        // Umbraco's BackOfficeSecurityRequirementsOperationFilterBase calls operation.Responses.Add("401", ...)
        // and operation.Responses.Add("403", ...), which throws ArgumentException whenever an action already
        // declares [ProducesResponseType(StatusCodes.Status401Unauthorized / Status403Forbidden)].
        // Snapshot any pre-declared 401/403 responses, let base.Apply add security requirements and default
        // responses, then restore the action-level responses so OpenAPI generation never throws.
        IOpenApiResponse? existing401 = null;
        IOpenApiResponse? existing403 = null;

        if (operation.Responses != null)
        {
            if (operation.Responses.TryGetValue("401", out var r401))
            {
                existing401 = r401;
                operation.Responses.Remove("401");
            }

            if (operation.Responses.TryGetValue("403", out var r403))
            {
                existing403 = r403;
                operation.Responses.Remove("403");
            }
        }

        base.Apply(operation, context);

        if (operation.Responses != null)
        {
            if (existing401 != null)
            {
                operation.Responses["401"] = existing401;
            }

            if (existing403 != null)
            {
                operation.Responses["403"] = existing403;
            }
        }
    }
}
