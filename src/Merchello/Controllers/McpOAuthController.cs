using System.Net;
using System.Text.Json;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Merchello.Controllers;

/// <summary>
/// OAuth 2.1 + PKCE + RFC 7591 Dynamic Client Registration + RFC 7009 Revocation endpoints for Merchello MCP.
/// </summary>
[ApiController]
[Route("merchello/oauth")]
[AllowAnonymous]
[EnableRateLimiting("mcp-oauth")]
public class McpOAuthController(IMcpOAuthService oauthService) : ControllerBase
{
    [HttpPost("register")]
    [Produces("application/json")]
    [ProducesResponseType<McpOAuthClientRegistrationResponseDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<McpOAuthErrorDto>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<McpOAuthErrorDto>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> RegisterClient(
        [FromBody] McpOAuthClientRegistrationRequestDto? request,
        CancellationToken ct = default)
    {
        if (!await oauthService.IsMcpEnabledAsync(ct))
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        if (request == null)
        {
            return BadRequest(new McpOAuthErrorDto
            {
                Error = "invalid_client_metadata",
                ErrorDescription = "Registration JSON body is required."
            });
        }

        var result = await oauthService.RegisterClientAsync(new RegisterMcpOAuthClientParameters
        {
            ClientName = request.ClientName ?? string.Empty,
            RedirectUris = request.RedirectUris ?? [],
            TokenEndpointAuthMethod = request.TokenEndpointAuthMethod,
            ClientIpAddress = HttpContext?.Connection?.RemoteIpAddress?.ToString()
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var errorMessage = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Client registration failed.";

            if (errorMessage.StartsWith("rate_limit_exceeded:", StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, new McpOAuthErrorDto
                {
                    Error = "too_many_requests",
                    ErrorDescription = errorMessage["rate_limit_exceeded:".Length..].Trim()
                });
            }

            return BadRequest(new McpOAuthErrorDto
            {
                Error = "invalid_client_metadata",
                ErrorDescription = errorMessage
            });
        }

        return StatusCode(StatusCodes.Status201Created, result.ResultObject);
    }

    [HttpGet("authorize")]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Authorize(
        [FromQuery(Name = "client_id")] string? clientId,
        [FromQuery(Name = "redirect_uri")] string? redirectUri,
        [FromQuery(Name = "response_type")] string? responseType,
        [FromQuery(Name = "code_challenge")] string? codeChallenge,
        [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod,
        [FromQuery(Name = "scope")] string? scope,
        [FromQuery(Name = "state")] string? state,
        CancellationToken ct = default)
    {
        if (!await oauthService.IsMcpEnabledAsync(ct))
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        var result = await oauthService.CreateAuthorizeRequestAsync(new ValidateMcpOAuthAuthorizeParameters
        {
            ClientId = clientId ?? string.Empty,
            RedirectUri = redirectUri ?? string.Empty,
            ResponseType = responseType ?? string.Empty,
            CodeChallenge = codeChallenge ?? string.Empty,
            CodeChallengeMethod = codeChallengeMethod ?? string.Empty,
            Scope = scope,
            State = state
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var errorMessage = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Invalid OAuth authorization request.";

            var encodedMessage = WebUtility.HtmlEncode(errorMessage);
            var html =
                "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Merchello MCP Authorization Error</title></head>" +
                "<body style=\"font-family:system-ui,sans-serif;max-width:560px;margin:64px auto;padding:0 16px;color:#1b264f;\">" +
                "<h1>Authorization Request Rejected</h1>" +
                $"<p>{encodedMessage}</p>" +
                "<p>Please return to your AI client and start the connection again.</p>" +
                "</body></html>";

            return new ContentResult
            {
                StatusCode = StatusCodes.Status400BadRequest,
                ContentType = "text/html; charset=utf-8",
                Content = html
            };
        }

        var pathBase = Request?.PathBase.HasValue == true
            ? Request.PathBase.Value!.TrimEnd('/')
            : string.Empty;
        var backofficeConsentUrl =
            $"{pathBase}/umbraco/section/merchello/dashboard/overview?mcpAuthorize={result.ResultObject.Id:D}";

        return Redirect(backofficeConsentUrl);
    }

    [HttpPost("token")]
    [Produces("application/json")]
    [ProducesResponseType<McpOAuthTokenResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<McpOAuthErrorDto>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<McpOAuthErrorDto>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ExchangeToken(CancellationToken ct = default)
    {
        if (!await oauthService.IsMcpEnabledAsync(ct))
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        var fields = await ReadFormOrJsonFieldsAsync(ct);
        if (fields == null)
        {
            return BadRequest(new McpOAuthErrorDto
            {
                Error = "invalid_request",
                ErrorDescription = "Token request must use application/x-www-form-urlencoded or application/json."
            });
        }

        var tokenRequest = new McpOAuthTokenRequest
        {
            GrantType = GetField(fields, "grant_type") ?? string.Empty,
            Code = GetField(fields, "code"),
            RedirectUri = GetField(fields, "redirect_uri"),
            CodeVerifier = GetField(fields, "code_verifier"),
            RefreshToken = GetField(fields, "refresh_token"),
            ClientId = GetField(fields, "client_id"),
            ClientSecret = GetField(fields, "client_secret"),
            ClientIpAddress = HttpContext?.Connection?.RemoteIpAddress?.ToString()
        };

        var result = await oauthService.ExchangeTokenAsync(tokenRequest, ct);
        if (result.Success && result.Response != null)
        {
            return Ok(result.Response);
        }

        if (result.StatusCode == StatusCodes.Status404NotFound)
        {
            return NotFound();
        }

        return StatusCode(result.StatusCode, new McpOAuthErrorDto
        {
            Error = result.Error ?? "invalid_request",
            ErrorDescription = result.ErrorDescription
        });
    }

    [HttpPost("revoke")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeToken(CancellationToken ct = default)
    {
        if (!await oauthService.IsMcpEnabledAsync(ct))
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        var fields = await ReadFormOrJsonFieldsAsync(ct);
        var token = fields != null ? GetField(fields, "token") : null;
        var clientId = fields != null ? GetField(fields, "client_id") : null;

        if (!string.IsNullOrWhiteSpace(token))
        {
            await oauthService.RevokeTokenAsync(token, clientId, ct);
        }

        // RFC 7009 §2.2: always return 200 OK even if the token was unknown or already revoked
        return Ok();
    }

    private async Task<Dictionary<string, string?>?> ReadFormOrJsonFieldsAsync(CancellationToken ct)
    {
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in form)
            {
                dict[kvp.Key] = kvp.Value.ToString();
            }

            return dict;
        }

        if (Request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(Request.Body, cancellationToken: ct);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString()
                        : prop.Value.ToString();
                }

                return dict;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }

    private static string? GetField(Dictionary<string, string?> fields, string key) =>
        fields.TryGetValue(key, out var val) ? val : null;
}
