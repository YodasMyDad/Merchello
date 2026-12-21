namespace Merchello.Core.Shared.Models;

/// <summary>
/// Opt-in reverse-proxy forwarded-header settings (<c>Merchello:ReverseProxy</c>)
/// so ASP.NET Core populates <c>HttpContext.Connection.RemoteIpAddress</c> accurately
/// behind Nginx, Cloudflare, Azure Front Door, or container ingress without trusting
/// spoofed <c>X-Forwarded-For</c> headers from untrusted callers.
/// </summary>
public class ReverseProxySettings
{
    /// <summary>
    /// When true, registers ASP.NET Core <c>UseForwardedHeaders()</c> in <c>PreRouting</c>
    /// ahead of Merchello rate limiting and store resolution. Defaults to false.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Maximum number of proxy hops to process from <c>X-Forwarded-For</c> (defaults to 1).
    /// </summary>
    public int? ForwardLimit { get; set; } = 1;

    /// <summary>
    /// Explicit trusted reverse-proxy IP addresses (e.g., <c>"127.0.0.1"</c>, <c>"10.0.0.5"</c>).
    /// </summary>
    public List<string> KnownProxies { get; set; } = [];

    /// <summary>
    /// Explicit trusted reverse-proxy CIDR networks (e.g., <c>"10.0.0.0/8"</c>, <c>"172.16.0.0/12"</c>).
    /// </summary>
    public List<string> KnownNetworks { get; set; } = [];

    /// <summary>
    /// When true, clears ASP.NET Core's default loopback-only <c>KnownProxies</c> and <c>KnownIPNetworks</c>
    /// before adding configured entries. Only set true when trusted proxy IPs/networks are explicitly
    /// enumerated or when network ingress guarantees untrusted callers cannot bypass the proxy.
    /// </summary>
    public bool ClearDefaultKnownProxies { get; set; }

    /// <summary>
    /// When true, forwards <c>X-Forwarded-Host</c> alongside <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c>.
    /// </summary>
    public bool ForwardHost { get; set; }
}
