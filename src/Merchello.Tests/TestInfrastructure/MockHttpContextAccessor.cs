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

    public MockHttpContextAccessor()
    {
        _session = new MockSession();
        _httpContext = new DefaultHttpContext();
        _httpContext.Features.Set<ISessionFeature>(new MockSessionFeature(_session));
    }

    /// <summary>
    /// False for work that no request waits for. The fixture has one request for a whole test, so calls that run side by
    /// side otherwise share what belongs to one request, such as its time limit for sending emails and webhooks.
    /// </summary>
    public bool HasRequest { get; set; } = true;

    public HttpContext? HttpContext
    {
        get => HasRequest ? _httpContext : null;
        set { }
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
}
