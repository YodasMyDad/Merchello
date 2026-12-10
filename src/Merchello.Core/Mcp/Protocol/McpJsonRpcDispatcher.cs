using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Prompts;
using Merchello.Core.Mcp.Resources;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Protocol;

public class McpJsonRpcDispatcher(
    IMcpToolRegistry toolRegistry,
    IMcpResourceProvider resourceProvider,
    IMcpPromptProvider promptProvider,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IRateLimiter rateLimiter,
    IMcpAuditService auditService,
    ILogger<McpJsonRpcDispatcher> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpJsonRpcDispatcher
{
    private const string SelfTestCredentialKind = "self_test";

    private static readonly JsonDocument EmptyObjectDoc = JsonDocument.Parse("{}");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public async Task<McpDispatchResult> DispatchAsync(
        string rawJsonBody,
        AuthenticatedMcpContext auth,
        string baseUrl,
        string requestId,
        string? clientProtocolVersionHeader,
        CancellationToken ct = default)
    {
        var hasUnsupportedProtocolHeader = !string.IsNullOrWhiteSpace(clientProtocolVersionHeader) &&
            !McpProtocolConstants.SupportedProtocolVersions.Contains(clientProtocolVersionHeader.Trim(), StringComparer.Ordinal);
        var protocolVersion = NegotiateVersion(clientProtocolVersionHeader);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJsonBody);
        }
        catch (JsonException)
        {
            return ErrorResponse(null, McpProtocolConstants.ParseError, "Parse error: invalid JSON payload.", protocolVersion);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ErrorResponse(null, McpProtocolConstants.InvalidRequest, "JSON-RPC request must be a JSON object.", protocolVersion);
            }

            var hasId = root.TryGetProperty("id", out var idElement) && idElement.ValueKind != JsonValueKind.Undefined;
            JsonNode? idValue = null;
            if (hasId && !TryCloneIdNode(idElement, out idValue))
            {
                return ErrorResponse(null, McpProtocolConstants.InvalidRequest, "JSON-RPC id must be a string, finite number, or null.", protocolVersion);
            }

            if (!root.TryGetProperty("jsonrpc", out var jsonRpcProp) ||
                jsonRpcProp.ValueKind != JsonValueKind.String ||
                !string.Equals(jsonRpcProp.GetString(), "2.0", StringComparison.Ordinal))
            {
                return ErrorResponse(idValue, McpProtocolConstants.InvalidRequest, "jsonrpc must be '2.0'.", protocolVersion);
            }

            if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
            {
                return ErrorResponse(idValue, McpProtocolConstants.InvalidRequest, "method must be a string.", protocolVersion);
            }

            var method = methodProp.GetString()!.Trim();
            if (hasUnsupportedProtocolHeader && !string.Equals(method, "initialize", StringComparison.Ordinal))
            {
                return new McpDispatchResult
                {
                    HttpStatusCode = 400,
                    JsonBody = SerializeError(
                        idValue,
                        McpProtocolConstants.InvalidRequest,
                        $"Unsupported MCP-Protocol-Version '{clientProtocolVersionHeader!.Trim()}'. Supported versions: {string.Join(", ", McpProtocolConstants.SupportedProtocolVersions)}."),
                    NegotiatedProtocolVersion = McpProtocolConstants.LatestProtocolVersion
                };
            }
            var hasParams = root.TryGetProperty("params", out var paramsElement) && paramsElement.ValueKind == JsonValueKind.Object;

            // Notifications (no id, or notifications/*) return 202 Accepted with empty body per Streamable HTTP spec
            if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return new McpDispatchResult
                {
                    HttpStatusCode = 202,
                    JsonBody = null,
                    NegotiatedProtocolVersion = protocolVersion
                };
            }

            return method switch
            {
                "initialize" => HandleInitialize(idValue, hasParams ? paramsElement : default, protocolVersion),
                "ping" => SuccessResponse(idValue, new { }, protocolVersion),
                "tools/list" => HandleToolsList(idValue, auth, protocolVersion),
                "tools/call" => await HandleToolsCallAsync(idValue, hasParams ? paramsElement : default, auth, baseUrl, requestId, protocolVersion, ct),
                "resources/list" => HandleResourcesList(idValue, auth, protocolVersion),
                "resources/templates/list" => HandleResourceTemplatesList(idValue, auth, protocolVersion),
                "resources/read" => await HandleResourcesReadAsync(idValue, hasParams ? paramsElement : default, auth, baseUrl, protocolVersion, ct),
                "prompts/list" => HandlePromptsList(idValue, protocolVersion),
                "prompts/get" => HandlePromptsGet(idValue, hasParams ? paramsElement : default, protocolVersion),
                _ => ErrorResponse(idValue, McpProtocolConstants.MethodNotFound, $"Method '{method}' is not supported.", protocolVersion)
            };
        }
    }

    public async Task<McpSelfTestResultDto> RunSelfTestProbeAsync(
        IUser currentUser,
        string baseUrl,
        CancellationToken ct = default)
    {
        var steps = new List<string>();
        var result = new McpSelfTestResultDto
        {
            ServerName = McpProtocolConstants.ServerName,
            ServerVersion = McpProtocolConstants.ServerVersion,
            Steps = steps
        };

        if (currentUser == null || !permissionEvaluator.HasSectionAccess(currentUser))
        {
            result.Succeeded = false;
            result.ErrorMessage = "Current Backoffice user does not have Merchello section access.";
            return result;
        }

        if (multiStoreService != null && storeContext != null && !storeContext.IsAllStoresScope)
        {
            var activeStore = storeContext.CurrentStoreId != Guid.Empty
                ? await multiStoreService.GetStoreByIdAsync(storeContext.CurrentStoreId, ct)
                : await multiStoreService.GetDefaultStoreAsync(ct);
            if (activeStore != null && !permissionEvaluator.HasStoreAccess(currentUser, activeStore))
            {
                result.Succeeded = false;
                result.ErrorMessage = $"Current Backoffice user does not have access to store '{activeStore.DisplayName}'.";
                return result;
            }
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var livePermissions = permissionEvaluator.GetEffectivePermissions(currentUser);
        var storeAllowedScopes = runtimeSettings.Mcp.AllowedScopes is { Count: > 0 }
            ? new HashSet<string>(runtimeSettings.Mcp.AllowedScopes, StringComparer.OrdinalIgnoreCase)
            : null;
        var effectiveScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in McpScopes.All)
        {
            if (storeAllowedScopes != null && !storeAllowedScopes.Contains(def.Name))
            {
                continue;
            }

            if (def.IsWriteScope && !runtimeSettings.Mcp.AllowWriteProposals)
            {
                continue;
            }

            if (McpScopes.CanUserHoldScope(def.Name, true, livePermissions))
            {
                effectiveScopes.Add(def.Name);
            }
        }

        var auth = new AuthenticatedMcpContext
        {
            CredentialKind = SelfTestCredentialKind,
            CredentialId = "self-test",
            CredentialPrefix = "self-test",
            UserKey = currentUser.Key,
            UserName = currentUser.Username ?? currentUser.Name ?? "self-test",
            GrantedScopes = effectiveScopes,
            EffectiveScopes = effectiveScopes,
            EffectivePermissions = livePermissions,
            AllowWriteProposals = runtimeSettings.Mcp.AllowWriteProposals,
            RateLimitLimit = 60,
            RateLimitRemaining = 60,
            RateLimitResetUnixSeconds = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds()
        };

        try
        {
            // 1. initialize
            var initReq = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = McpProtocolConstants.LatestProtocolVersion,
                    clientInfo = new { name = "merchello-self-test", version = "1.0" },
                    capabilities = new { }
                }
            });
            var initResp = await DispatchAsync(initReq, auth, baseUrl, "self-test-1", McpProtocolConstants.LatestProtocolVersion, ct);
            if (initResp.HttpStatusCode != 200 || string.IsNullOrWhiteSpace(initResp.JsonBody))
            {
                result.ErrorMessage = "MCP initialize probe failed.";
                return result;
            }

            result.ProtocolVersion = initResp.NegotiatedProtocolVersion;
            steps.Add($"initialize -> OK ({initResp.NegotiatedProtocolVersion})");

            // 2. tools/list
            var toolsResp = await DispatchAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
                auth,
                baseUrl,
                "self-test-2",
                result.ProtocolVersion,
                ct);
            using (var toolsDoc = JsonDocument.Parse(toolsResp.JsonBody!))
            {
                result.ToolCount = toolsDoc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength();
            }
            steps.Add($"tools/list -> OK ({result.ToolCount} authorized tools)");

            // 3. resources/list + resources/read (first authorized resource if any)
            var resResp = await DispatchAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"resources/list\"}",
                auth,
                baseUrl,
                "self-test-3",
                result.ProtocolVersion,
                ct);
            string? firstResourceUri = null;
            using (var resDoc = JsonDocument.Parse(resResp.JsonBody!))
            {
                var arr = resDoc.RootElement.GetProperty("result").GetProperty("resources");
                result.ResourceCount = arr.GetArrayLength();
                if (result.ResourceCount > 0)
                {
                    firstResourceUri = arr[0].GetProperty("uri").GetString();
                }
            }
            steps.Add($"resources/list -> OK ({result.ResourceCount} authorized resources)");

            if (!string.IsNullOrWhiteSpace(firstResourceUri))
            {
                var readReq = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 4,
                    method = "resources/read",
                    @params = new { uri = firstResourceUri }
                });
                var readResp = await DispatchAsync(readReq, auth, baseUrl, "self-test-4", result.ProtocolVersion, ct);
                if (readResp.HttpStatusCode != 200 || readResp.JsonBody!.Contains("\"error\"", StringComparison.Ordinal))
                {
                    result.ErrorMessage = $"resources/read probe failed for {firstResourceUri}.";
                    return result;
                }

                steps.Add($"resources/read ({firstResourceUri}) -> OK");
            }

            // 3b. resources/templates/list
            var templatesResp = await DispatchAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":40,\"method\":\"resources/templates/list\"}",
                auth,
                baseUrl,
                "self-test-3b",
                result.ProtocolVersion,
                ct);
            using (var templatesDoc = JsonDocument.Parse(templatesResp.JsonBody!))
            {
                result.ResourceTemplateCount = templatesDoc.RootElement.GetProperty("result").GetProperty("resourceTemplates").GetArrayLength();
            }
            steps.Add($"resources/templates/list -> OK ({result.ResourceTemplateCount} resource templates)");

            // 4. prompts/list
            var promptsResp = await DispatchAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"prompts/list\"}",
                auth,
                baseUrl,
                "self-test-5",
                result.ProtocolVersion,
                ct);
            using (var promptsDoc = JsonDocument.Parse(promptsResp.JsonBody!))
            {
                result.PromptCount = promptsDoc.RootElement.GetProperty("result").GetProperty("prompts").GetArrayLength();
            }
            steps.Add($"prompts/list -> OK ({result.PromptCount} guided prompts)");

            result.Succeeded = true;
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "MCP self-test probe encountered an unexpected error.");
            result.Succeeded = false;
            result.ErrorMessage = ex.Message;
            return result;
        }
    }

    private McpDispatchResult HandleInitialize(JsonNode? id, JsonElement paramsElement, string headerVersion)
    {
        var requestedVersion = headerVersion;
        if (paramsElement.ValueKind == JsonValueKind.Object &&
            paramsElement.TryGetProperty("protocolVersion", out var verProp) &&
            verProp.ValueKind == JsonValueKind.String)
        {
            requestedVersion = NegotiateVersion(verProp.GetString());
        }

        var result = new
        {
            protocolVersion = requestedVersion,
            capabilities = new
            {
                tools = new { listChanged = false },
                resources = new { subscribe = false, listChanged = false },
                prompts = new { listChanged = false }
            },
            serverInfo = new
            {
                name = McpProtocolConstants.ServerName,
                version = McpProtocolConstants.ServerVersion
            },
            instructions = "Merchello built-in MCP server. All mutations are staged as human-reviewed proposals or uncommitted DataSync sessions (use list_proposals / get_proposal to track approval status); never ask for or submit secret API keys/passwords in chat. Filter tools per request via ?modes=, ?collections=, ?slices=, or ?readonly=true (or X-Merchello-Mcp-* headers). Credentials are pinned to their issuing store; to target another store, use a credential minted for that store with header X-Merchello-Store: <storeKey>."
        };

        return SuccessResponse(id, result, requestedVersion);
    }

    private McpDispatchResult HandleToolsList(JsonNode? id, AuthenticatedMcpContext auth, string protocolVersion)
    {
        var authorizedTools = toolRegistry.GetAuthorizedTools(auth);
        var toolDescriptors = new List<object>(authorizedTools.Count);

        foreach (var tool in authorizedTools)
        {
            JsonNode? schemaNode;
            try
            {
                schemaNode = JsonNode.Parse(string.IsNullOrWhiteSpace(tool.InputSchemaJson)
                    ? "{\"type\":\"object\",\"properties\":{}}"
                    : tool.InputSchemaJson);
            }
            catch (JsonException)
            {
                schemaNode = JsonNode.Parse("{\"type\":\"object\",\"properties\":{}}");
            }

            toolDescriptors.Add(new
            {
                name = tool.Name,
                title = tool.Title,
                description = tool.Description,
                inputSchema = schemaNode,
                annotations = new
                {
                    title = tool.Title,
                    readOnlyHint = tool.ReadOnlyHint,
                    destructiveHint = false,
                    idempotentHint = tool.IdempotentHint,
                    openWorldHint = tool.OpenWorldHint
                }
            });
        }

        return SuccessResponse(id, new { tools = toolDescriptors }, protocolVersion);
    }

    private async Task<McpDispatchResult> HandleToolsCallAsync(
        JsonNode? id,
        JsonElement paramsElement,
        AuthenticatedMcpContext auth,
        string baseUrl,
        string requestId,
        string protocolVersion,
        CancellationToken ct)
    {
        if (paramsElement.ValueKind != JsonValueKind.Object ||
            !paramsElement.TryGetProperty("name", out var nameProp) ||
            nameProp.ValueKind != JsonValueKind.String)
        {
            return ErrorResponse(id, McpProtocolConstants.InvalidParams, "tools/call requires params.name.", protocolVersion);
        }

        var toolName = nameProp.GetString()!.Trim();
        JsonElement arguments;
        if (paramsElement.TryGetProperty("arguments", out var argsProp))
        {
            if (argsProp.ValueKind == JsonValueKind.Object)
            {
                arguments = argsProp;
            }
            else if (argsProp.ValueKind == JsonValueKind.Null)
            {
                arguments = EmptyObjectDoc.RootElement;
            }
            else
            {
                return ErrorResponse(
                    id,
                    McpProtocolConstants.InvalidParams,
                    "tools/call params.arguments must be a JSON object when provided.",
                    protocolVersion);
            }
        }
        else
        {
            arguments = EmptyObjectDoc.RootElement;
        }

        // Enforce daily store tool-call quota (skipped for in-process self-test probe)
        if (!string.Equals(auth.CredentialKind, SelfTestCredentialKind, StringComparison.Ordinal))
        {
            var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            var dailyQuota = Math.Max(1, runtimeSettings.Mcp.DailyToolCallQuota);
            var utcNow = DateTime.UtcNow;
            var storeScopeKey = storeContext?.CurrentStoreId is { } storeId && storeId != Guid.Empty
                ? storeId.ToString("N")
                : "default";
            var quotaKey = $"mcp-daily-quota:{storeScopeKey}:{utcNow:yyyy-MM-dd}";
            var quotaResult = rateLimiter.TryAcquire(quotaKey, dailyQuota, TimeSpan.FromHours(24));

            if (!quotaResult.IsAllowed)
            {
                var nextMidnight = utcNow.Date.AddDays(1);
                var retryAfter = Math.Max(60, (int)Math.Ceiling((nextMidnight - utcNow).TotalSeconds));
                return new McpDispatchResult
                {
                    HttpStatusCode = 429,
                    JsonBody = SerializeError(id, McpProtocolConstants.QuotaExceeded, $"Daily MCP tool call quota ({dailyQuota}/day) exceeded."),
                    NegotiatedProtocolVersion = protocolVersion,
                    RetryAfterSeconds = retryAfter
                };
            }
        }

        if (!toolRegistry.TryGetAuthorizedTool(toolName, auth, out var tool, out var denialReason) || tool == null)
        {
            var isUnknown = denialReason?.StartsWith("Unknown tool", StringComparison.OrdinalIgnoreCase) == true;
            var code = isUnknown ? McpProtocolConstants.InvalidParams : McpProtocolConstants.Forbidden;
            return ErrorResponse(id, code, denialReason ?? $"Tool '{toolName}' is not available.", protocolVersion);
        }

        var sw = Stopwatch.StartNew();
        McpToolResult toolResult;
        var succeeded = false;
        try
        {
            if (tool.IsStageTool && McpOutputFilter.ContainsSensitiveKeyOrSecret(arguments))
            {
                toolResult = McpToolResult.Error(
                    "secret_rejected",
                    "Never pass API keys, passwords, private keys, or secrets through chat. Omit sensitive fields — Merchello will generate a secure Backoffice handoff link where the merchant enters them directly.");
                succeeded = false;
            }
            else
            {
                var execCtx = new McpToolExecutionContext
                {
                    Auth = auth,
                    BaseUrl = baseUrl,
                    RequestId = requestId
                };
                toolResult = await tool.ExecuteAsync(execCtx, arguments, ct);
                succeeded = !toolResult.IsError;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "MCP tool '{ToolName}' failed unexpectedly.", tool.Name);
            toolResult = McpToolResult.Error("tool_execution_failed", "An unexpected error occurred while executing the tool.");
        }
        finally
        {
            sw.Stop();
        }

        string textOutput;
        if (!string.IsNullOrEmpty(toolResult.Text))
        {
            textOutput = McpOutputFilter.RedactSecrets(toolResult.Text);
        }
        else
        {
            var serialized = JsonSerializer.Serialize(toolResult.Data ?? new { }, JsonOptions);
            if (tool.UntrustedOutputKeys.Count > 0)
            {
                serialized = McpUntrustedWrapper.WrapJsonString(serialized, tool.UntrustedOutputKeys);
            }

            textOutput = McpOutputFilter.RedactSecrets(serialized);
        }

        if (!string.Equals(auth.CredentialKind, SelfTestCredentialKind, StringComparison.Ordinal))
        {
            await auditService.RecordAsync(new RecordMcpAuditParameters
            {
                EntityType = McpAuditService.EntityTypeToolCall,
                EntityId = Guid.TryParse(auth.CredentialId, out var credGuid) ? credGuid : Guid.Empty,
                EntityReference = tool.Name,
                Action = tool.IsStageTool ? AuditAction.Custom : AuditAction.Viewed,
                ActionDescription = $"mcp.tool.{tool.Name}",
                UserId = auth.UserKey,
                UserName = auth.UserName,
                IpHash = auth.ClientIpHash,
                ExtendedData = new Dictionary<string, object>
                {
                    ["toolName"] = tool.Name,
                    ["succeeded"] = succeeded,
                    ["latencyMs"] = sw.ElapsedMilliseconds,
                    ["credentialKind"] = auth.CredentialKind,
                    ["credentialId"] = auth.CredentialId
                }
            }, ct);
        }

        JsonObject? structuredContent = null;
        if (!toolResult.IsError && McpProtocolConstants.SupportsStructuredContent(protocolVersion))
        {
            try
            {
                if (JsonNode.Parse(textOutput) is JsonObject parsedObj)
                {
                    structuredContent = parsedObj;
                }
            }
            catch (JsonException)
            {
                structuredContent = null;
            }
        }

        object payload = structuredContent != null
            ? new
            {
                content = new[]
                {
                    new { type = "text", text = textOutput }
                },
                structuredContent,
                isError = toolResult.IsError
            }
            : new
            {
                content = new[]
                {
                    new { type = "text", text = textOutput }
                },
                isError = toolResult.IsError
            };

        return SuccessResponse(id, payload, protocolVersion);
    }

    private McpDispatchResult HandleResourcesList(JsonNode? id, AuthenticatedMcpContext auth, string protocolVersion)
    {
        var resources = resourceProvider.ListResources(auth)
            .Select(r => new
            {
                uri = r.Uri,
                name = r.Name,
                description = r.Description,
                mimeType = r.MimeType
            })
            .ToList();

        return SuccessResponse(id, new { resources }, protocolVersion);
    }

    private McpDispatchResult HandleResourceTemplatesList(JsonNode? id, AuthenticatedMcpContext auth, string protocolVersion)
    {
        var resourceTemplates = resourceProvider.ListResourceTemplates(auth)
            .Select(t => new
            {
                uriTemplate = t.UriTemplate,
                name = t.Name,
                description = t.Description,
                mimeType = t.MimeType
            })
            .ToList();

        return SuccessResponse(id, new { resourceTemplates }, protocolVersion);
    }

    private async Task<McpDispatchResult> HandleResourcesReadAsync(
        JsonNode? id,
        JsonElement paramsElement,
        AuthenticatedMcpContext auth,
        string baseUrl,
        string protocolVersion,
        CancellationToken ct)
    {
        if (paramsElement.ValueKind != JsonValueKind.Object ||
            !paramsElement.TryGetProperty("uri", out var uriProp) ||
            uriProp.ValueKind != JsonValueKind.String)
        {
            return ErrorResponse(id, McpProtocolConstants.InvalidParams, "resources/read requires params.uri.", protocolVersion);
        }

        var uri = uriProp.GetString()!.Trim();
        var (found, authorized, mimeType, text, errorMessage) =
            await resourceProvider.ReadResourceAsync(uri, auth, baseUrl, ct);

        if (!found)
        {
            return ErrorResponse(id, McpProtocolConstants.InvalidParams, errorMessage ?? $"Unknown resource '{uri}'.", protocolVersion);
        }

        if (!authorized)
        {
            return ErrorResponse(id, McpProtocolConstants.Forbidden, errorMessage ?? "Forbidden.", protocolVersion);
        }

        return SuccessResponse(id, new
        {
            contents = new[]
            {
                new
                {
                    uri,
                    mimeType = mimeType ?? "application/json",
                    text = McpOutputFilter.RedactSecrets(text ?? "{}")
                }
            }
        }, protocolVersion);
    }

    private McpDispatchResult HandlePromptsList(JsonNode? id, string protocolVersion)
    {
        var prompts = promptProvider.ListPrompts()
            .Select(p => new
            {
                name = p.Name,
                description = p.Description,
                arguments = p.Arguments.Select(a => new
                {
                    name = a.Name,
                    description = a.Description,
                    required = a.Required
                }).ToList()
            })
            .ToList();

        return SuccessResponse(id, new { prompts }, protocolVersion);
    }

    private McpDispatchResult HandlePromptsGet(JsonNode? id, JsonElement paramsElement, string protocolVersion)
    {
        if (paramsElement.ValueKind != JsonValueKind.Object ||
            !paramsElement.TryGetProperty("name", out var nameProp) ||
            nameProp.ValueKind != JsonValueKind.String)
        {
            return ErrorResponse(id, McpProtocolConstants.InvalidParams, "prompts/get requires params.name.", protocolVersion);
        }

        var name = nameProp.GetString()!.Trim();
        Dictionary<string, string>? args = null;
        if (paramsElement.TryGetProperty("arguments", out var argsProp))
        {
            if (argsProp.ValueKind == JsonValueKind.Object)
            {
                args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in argsProp.EnumerateObject())
                {
                    args[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.ToString();
                }
            }
            else if (argsProp.ValueKind != JsonValueKind.Null)
            {
                return ErrorResponse(
                    id,
                    McpProtocolConstants.InvalidParams,
                    "prompts/get params.arguments must be a JSON object when provided.",
                    protocolVersion);
            }
        }

        if (!promptProvider.TryGetPrompt(name, args, out var description, out var messages) || messages == null)
        {
            return ErrorResponse(id, McpProtocolConstants.InvalidParams, $"Unknown prompt '{name}'.", protocolVersion);
        }

        return SuccessResponse(id, new
        {
            description,
            messages = messages.Select(m => new
            {
                role = m.Role,
                content = new { type = "text", text = m.Text }
            }).ToList()
        }, protocolVersion);
    }

    private static string NegotiateVersion(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var trimmed = requested.Trim();
            if (McpProtocolConstants.SupportedProtocolVersions.Contains(trimmed, StringComparer.Ordinal))
            {
                return trimmed;
            }

            return McpProtocolConstants.LatestProtocolVersion;
        }

        return McpProtocolConstants.DefaultProtocolVersion;
    }

    private static bool TryCloneIdNode(JsonElement idElement, out JsonNode? node)
    {
        switch (idElement.ValueKind)
        {
            case JsonValueKind.String:
                node = JsonValue.Create(idElement.GetString());
                return true;
            case JsonValueKind.Number when idElement.TryGetInt64(out var l):
                node = JsonValue.Create(l);
                return true;
            case JsonValueKind.Number when idElement.TryGetDecimal(out var d):
                node = JsonValue.Create(d);
                return true;
            case JsonValueKind.Number when idElement.TryGetDouble(out var dbl) && double.IsFinite(dbl):
                node = JsonValue.Create(dbl);
                return true;
            case JsonValueKind.Null:
                node = null;
                return true;
            default:
                node = null;
                return false;
        }
    }

    private static McpDispatchResult SuccessResponse(JsonNode? id, object result, string protocolVersion)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = JsonSerializer.SerializeToNode(result, JsonOptions)
        };

        return new McpDispatchResult
        {
            HttpStatusCode = 200,
            JsonBody = envelope.ToJsonString(JsonOptions),
            NegotiatedProtocolVersion = protocolVersion
        };
    }

    private static McpDispatchResult ErrorResponse(JsonNode? id, int code, string message, string protocolVersion) => new()
    {
        HttpStatusCode = 200,
        JsonBody = SerializeError(id, code, message),
        NegotiatedProtocolVersion = protocolVersion
    };

    private static string SerializeError(JsonNode? id, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };

        return envelope.ToJsonString(JsonOptions);
    }
}
