using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace Merchello.Routing;

/// <summary>
/// Gives a request its form back that <see cref="KeepFormUnreadPolicy"/> hid from Umbraco.
/// </summary>
internal sealed class RestoreFormPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    public override int Order => KeepFormUnreadPolicy.UmbracoOrder + 1;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => true;

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        if (httpContext.Features.Get<IFormFeature>() is UnreadFormFeature hidden)
        {
            httpContext.Features.Set(hidden.Original);
        }

        return Task.CompletedTask;
    }
}
