import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { McpProposalDetailDto } from "@mcp/types/mcp.types.js";

export interface McpProviderHandoffModalData {
  proposalId: string;
}

export interface McpProviderHandoffModalValue {
  completed?: boolean;
  proposal?: McpProposalDetailDto;
}

export const MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL = new UmbModalToken<
  McpProviderHandoffModalData,
  McpProviderHandoffModalValue
>("Merchello.Mcp.ProviderHandoff.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
