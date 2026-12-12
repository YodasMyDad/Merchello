using System.Text;
using System.Text.Json;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Merchello.Controllers;

/// <summary>
/// Stateless Streamable HTTP MCP endpoint (<c>POST /merchello/mcp</c>, MCP <c>2025-03-26</c> / <c>2025-06-18</c> / <c>2025-11-25</c>).
/// Supports optional Umbraco-MCP-style tool filtering via query params (<c>?modes=</c>, <c>?collections=</c>,
/// <c>?excludeCollections=</c>, <c>?slices=</c>, <c>?excludeSlices=</c>, <c>?readonly=true</c>) or <c>X-Merchello-Mcp-*</c> headers.
/// Off by default behind double kill-switch (<c>Merchello:Mcp:AllowEnable</c> AND <c>MerchelloStore.Mcp.Enabled</c>).
/// </summary>
[ApiController]
[Route("merchello/mcp")]
[AllowAnonymous]
[EnableRateLimiting("mcp")]
public class McpEndpointController(
    IMcpOAuthService oauthService,
    IMcpRequestAuthenticator authenticator,
    IMcpJsonRpcDispatcher dispatcher,
    IMerchelloStoreSettingsService storeSettingsService,
    IOptionsMonitor<McpOptions> mcpOptions) : ControllerBase
{
    [HttpOptions]
    public IActionResult Preflight()
    {
        ApplyCorsHeaders();
        Response.Headers.Allow = "POST, DELETE, OPTIONS";
        return NoContent();
    }

    [HttpGet]
    public async Task<IActionResult> GetStream(CancellationToken ct = default)
    {
        ApplyCorsHeaders();
        if (!await oauthService.IsMcpEnabledAsync(ct))
        {
            return NotFound();
        }

        // Stateless Streamable HTTP endpoint does not open persistent SSE streams on GET
        Response.Headers.Allow = "POST, DELETE, OPTIONS";
        return StatusCode(StatusCodes.Status405MethodNotAllowed);
    }

    [HttpDelete]
    public async Task<IActionResult> DeleteSession(CancellationToken ct = default)
    {
        ApplyCorsHeaders();
        if (!await oauthService.IsMcpEnabledAsync(ct))
        {
            return NotFound();
        }

        return NoContent();
    }

    [HttpPost]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<IActionResult> PostRpc(CancellationToken ct = default)
    {
        ApplyCorsHeaders();
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        var authHeader = Request.Headers.Authorization.FirstOrDefault();
        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString();
        var authOutcome = await authenticator.AuthenticateAsync(authHeader, clientIp, ct);

        if (authOutcome.Status == McpAuthStatus.Disabled)
        {
            return NotFound();
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var baseUrl = McpUrlHelper.ResolveBaseUrl(
            runtimeSettings,
            Request.Scheme,
            Request.Host.Value,
            Request.PathBase.Value);

        if (authOutcome.Status is McpAuthStatus.MissingOrInvalidToken or McpAuthStatus.UserUnavailable)
        {
            Response.Headers.WWWAuthenticate =
                $"Bearer resource_metadata=\"{baseUrl}{McpUrlHelper.ProtectedResourceMetadataPath}\"";
            return Unauthorized(new
            {
                error = authOutcome.ErrorCode ?? "invalid_token",
                error_description = authOutcome.ErrorDescription ?? "Unauthorized."
            });
        }

        ApplyRateLimitHeaders(authOutcome.RateLimitLimit, authOutcome.RateLimitRemaining, authOutcome.RateLimitResetUnixSeconds);

        if (authOutcome.Status == McpAuthStatus.RateLimited || !authOutcome.IsAuthenticated)
        {
            if (authOutcome.RetryAfterSeconds.HasValue)
            {
                Response.Headers.RetryAfter = authOutcome.RetryAfterSeconds.Value.ToString();
            }

            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                error = authOutcome.ErrorCode ?? "rate_limit_exceeded",
                error_description = authOutcome.ErrorDescription ?? "Too many requests."
            });
        }

        var opts = mcpOptions.CurrentValue;
        var maxStandardBytes = Math.Max(1024, opts.MaxPayloadBytes);
        var maxImportBytes = Math.Max(maxStandardBytes, opts.MaxImportCsvBytes);

        if (Request.ContentLength.HasValue && Request.ContentLength.Value > maxImportBytes)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new
            {
                error = "payload_too_large",
                error_description = $"Request body exceeds maximum allowed size ({maxImportBytes} bytes)."
            });
        }

        var (rawBody, exceededCap) = await ReadBodyBoundedAsync(Request.Body, maxImportBytes, ct);
        if (exceededCap)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new
            {
                error = "payload_too_large",
                error_description = $"Request body exceeds maximum allowed size ({maxImportBytes} bytes)."
            });
        }

        var bodyBytes = Encoding.UTF8.GetBytes(rawBody);
        if (bodyBytes.Length > maxStandardBytes &&
            !IsStageProductImportToolCall(bodyBytes))
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new
            {
                error = "payload_too_large",
                error_description = $"Standard MCP RPC body exceeds maximum allowed size ({maxStandardBytes} bytes)."
            });
        }

        var requestId = HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N");
        var rawClientVersion = Request.Headers["MCP-Protocol-Version"].ToString();
        var clientVersion = string.IsNullOrWhiteSpace(rawClientVersion) ? null : rawClientVersion.Trim();
        var toolFilter = ParseToolFilterFromRequest();
        var authContext = authOutcome.Context!.WithToolFilter(toolFilter);

        var dispatchResult = await dispatcher.DispatchAsync(
            rawBody,
            authContext,
            baseUrl,
            requestId,
            clientVersion,
            ct);

        Response.Headers["MCP-Protocol-Version"] = dispatchResult.NegotiatedProtocolVersion;
        Response.Headers["X-Request-Id"] = requestId;

        if (dispatchResult.RetryAfterSeconds.HasValue)
        {
            Response.Headers.RetryAfter = dispatchResult.RetryAfterSeconds.Value.ToString();
        }

        if (dispatchResult.HttpStatusCode == StatusCodes.Status202Accepted || dispatchResult.JsonBody == null)
        {
            return StatusCode(dispatchResult.HttpStatusCode);
        }

        return new ContentResult
        {
            StatusCode = dispatchResult.HttpStatusCode,
            ContentType = "application/json; charset=utf-8",
            Content = dispatchResult.JsonBody
        };
    }

    private McpToolFilter? ParseToolFilterFromRequest() =>
        McpToolFilter.Parse(
            modes: [Request.Query["modes"].ToString(), Request.Headers["X-Merchello-Mcp-Modes"].ToString()],
            includeCollections: [Request.Query["collections"].ToString(), Request.Headers["X-Merchello-Mcp-Collections"].ToString()],
            excludeCollections: [Request.Query["excludeCollections"].ToString(), Request.Headers["X-Merchello-Mcp-Exclude-Collections"].ToString()],
            includeSlices: [Request.Query["slices"].ToString(), Request.Headers["X-Merchello-Mcp-Slices"].ToString()],
            excludeSlices: [Request.Query["excludeSlices"].ToString(), Request.Headers["X-Merchello-Mcp-Exclude-Slices"].ToString()],
            readOnlyValues: [Request.Query["readonly"].ToString(), Request.Headers["X-Merchello-Mcp-Readonly"].ToString()]);

    private void ApplyCorsHeaders()
    {
        Response.Headers.AccessControlAllowOrigin = "*";
        Response.Headers.AccessControlAllowMethods = "POST, DELETE, OPTIONS";
        Response.Headers.AccessControlAllowHeaders =
            "Authorization, Content-Type, MCP-Protocol-Version, Mcp-Session-Id, Accept, X-Merchello-Store, " +
            "X-Merchello-Mcp-Modes, X-Merchello-Mcp-Collections, X-Merchello-Mcp-Exclude-Collections, " +
            "X-Merchello-Mcp-Slices, X-Merchello-Mcp-Exclude-Slices, X-Merchello-Mcp-Readonly";
        Response.Headers.AccessControlExposeHeaders =
            "MCP-Protocol-Version, X-Request-Id, X-RateLimit-Limit, X-RateLimit-Remaining, X-RateLimit-Reset";
        Response.Headers.AccessControlMaxAge = "86400";
    }

    private void ApplyRateLimitHeaders(int? limit, int? remaining, long? resetUnix)
    {
        if (limit.HasValue)
        {
            Response.Headers["X-RateLimit-Limit"] = limit.Value.ToString();
        }

        if (remaining.HasValue)
        {
            Response.Headers["X-RateLimit-Remaining"] = remaining.Value.ToString();
        }

        if (resetUnix.HasValue)
        {
            Response.Headers["X-RateLimit-Reset"] = resetUnix.Value.ToString();
        }
    }

    private static async Task<(string Body, bool ExceededCap)> ReadBodyBoundedAsync(
        Stream stream,
        int maxBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return (string.Empty, true);
            }

            ms.Write(buffer, 0, read);
        }

        return (Encoding.UTF8.GetString(ms.ToArray()), false);
    }

    internal static bool IsStageProductImportToolCall(ReadOnlySpan<byte> utf8Bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8Bytes, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });

            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            var isToolsCall = false;
            var isStageProductImport = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return false;
                }

                if (reader.ValueTextEquals("method"))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    isToolsCall = reader.TokenType == JsonTokenType.String &&
                                  reader.ValueTextEquals("tools/call");
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("params"))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        isStageProductImport = false;
                        while (reader.Read())
                        {
                            if (reader.TokenType == JsonTokenType.EndObject)
                            {
                                break;
                            }

                            if (reader.TokenType != JsonTokenType.PropertyName)
                            {
                                return false;
                            }

                            if (reader.ValueTextEquals("name"))
                            {
                                if (!reader.Read())
                                {
                                    return false;
                                }

                                isStageProductImport = reader.TokenType == JsonTokenType.String &&
                                                       reader.ValueTextEquals("stage_product_import");
                                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                {
                                    reader.Skip();
                                }
                            }
                            else
                            {
                                if (!reader.Read())
                                {
                                    return false;
                                }

                                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                {
                                    reader.Skip();
                                }
                            }
                        }
                    }
                    else
                    {
                        isStageProductImport = false;
                        if (reader.TokenType == JsonTokenType.StartArray)
                        {
                            reader.Skip();
                        }
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        reader.Skip();
                    }
                }
            }

            return isToolsCall && isStageProductImport;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
