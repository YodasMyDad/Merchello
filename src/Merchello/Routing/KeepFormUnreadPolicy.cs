using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Umbraco.Cms.Web.Common.Controllers;
using Umbraco.Cms.Web.Website.Controllers;

namespace Merchello.Routing;

/// <summary>
/// Keeps Umbraco from reading the body of a request that is for an endpoint of Merchello.
/// <para>
/// Umbraco's <c>EagerMatcherPolicy</c> looks for the field <c>ufprt</c> of its own forms in every posted form while the
/// endpoint is still being picked. That is before the sign-in check, before <c>[RequestSizeLimit]</c> and
/// <c>[RequestFormLimits]</c>, and it leaves nothing for an action that reads the body itself, such as a webhook. Only
/// surface and render controllers use that field.
/// </para>
/// <see cref="RestoreFormPolicy"/> puts the form back right after.
/// </summary>
internal sealed class KeepFormUnreadPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    /// <summary>The order of Umbraco's policy, which is internal.</summary>
    internal const int UmbracoOrder = int.MinValue + 10;

    private static readonly Assembly OwnAssembly = typeof(KeepFormUnreadPolicy).Assembly;

    public override int Order => UmbracoOrder - 1;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => endpoints.Any(IsOwn);

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        if (httpContext.Request.HasFormContentType && IsForOwnEndpoint(httpContext.Request.Method, candidates))
        {
            httpContext.Features.Set<IFormFeature>(new UnreadFormFeature(httpContext.Features.Get<IFormFeature>()));
        }

        return Task.CompletedTask;
    }

    private static bool IsForOwnEndpoint(string method, CandidateSet candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates.IsValidCandidate(i) &&
                candidates[i].Endpoint is { } endpoint &&
                IsOwn(endpoint) &&
                endpoint.Metadata.GetMetadata<IHttpMethodMetadata>() is var methods &&
                (methods is not { HttpMethods.Count: > 0 } || methods.HttpMethods.Contains(method, StringComparer.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOwn(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo is { } controller &&
        controller.Assembly == OwnAssembly &&
        !typeof(SurfaceController).IsAssignableFrom(controller) &&
        !typeof(RenderController).IsAssignableFrom(controller);
}
