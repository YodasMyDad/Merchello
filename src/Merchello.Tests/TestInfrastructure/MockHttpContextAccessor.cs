using Merchello.Core.Webhooks.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Mock HTTP context accessor for testing checkout flows that require session storage.
/// Provides an in-memory session implementation for test isolation.
/// </summary>
public class MockHttpContextAccessor : IHttpContextAccessor
{
    private readonly DefaultHttpContext _httpContext;
    private readonly MockSession _session;
    private readonly AsyncLocal<HttpContext?> _ownRequest = new();

    public MockHttpContextAccessor()
    {
        _session = new MockSession();
        _httpContext = CreateRequest();
    }

    /// <summary>
    /// False for work that no request waits for. The fixture has one request for a whole test, so calls that run side by
    /// side otherwise share what belongs to one request, such as its time limit for sending emails and webhooks.
    /// </summary>
    public bool HasRequest { get; set; } = true;

    public HttpContext? HttpContext
    {
        get => HasRequest ? _ownRequest.Value ?? _httpContext : null;
        set { }
    }

    /// <summary>
    /// Gives the rest of the current async method, and what it calls, a request of its own in the same session. Use it in
    /// calls that a test runs side by side: what the shop keeps for one request is not safe for use by several threads.
    /// </summary>
    public void StartOwnRequest() => _ownRequest.Value = CreateRequest();

    /// <summary>
    /// Sets how long the current request may wait in total for emails and webhooks, instead of the five seconds of a shop.
    /// Give a test that is not about this limit plenty of time: on a busy computer five seconds can be too short.
    /// </summary>
    internal InlineDeliveryBudget SetDeliveryLimit(TimeSpan limit)
    {
        var budget = new InlineDeliveryBudget(limit);
        _httpContext.Items[InlineDeliveryBudget.RequestItemKey] = budget;
        return budget;
    }

    /// <summary>
    /// Clears all session data and per-request items. Call this in test setup for isolation.
    /// </summary>
    public void ClearSession()
    {
        _session.Clear();
        _httpContext.Items.Clear();
        HasRequest = true;
    }

    /// <summary>
    /// Gets the mock session for direct access in tests.
    /// </summary>
    public ISession Session => _session;

    private DefaultHttpContext CreateRequest()
    {
        var request = new DefaultHttpContext { Items = new MockRequestItems() };
        request.Features.Set<ISessionFeature>(new MockSessionFeature(_session));

        // ASP.NET Core makes these on first use, which is not safe when several threads do that at the same moment.
        _ = (request.Request.Cookies, request.Request.Query, request.User);
        return request;
    }
}
