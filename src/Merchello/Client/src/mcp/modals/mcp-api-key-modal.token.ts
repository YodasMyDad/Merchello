import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { CreateMcpApiKeyResultDto, McpScopeInfoDto } from "@mcp/types/mcp.types.js";

export interface McpApiKeyModalData {
  supportedScopes: McpScopeInfoDto[];
  allowWriteProposals: boolean;
  defaultRateLimitPerMinute: number;
}

export interface McpApiKeyModalValue {
  created?: boolean;
  result?: CreateMcpApiKeyResultDto;
}

export const MERCHELLO_MCP_API_KEY_MODAL = new UmbModalToken<
  McpApiKeyModalData,
  McpApiKeyModalValue
>("Merchello.Mcp.ApiKey.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
