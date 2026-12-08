import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { McpProposalDetailDto } from "@mcp/types/mcp.types.js";

export interface McpProposalReviewModalData {
  proposalId: string;
}

export interface McpProposalReviewModalValue {
  changed?: boolean;
  proposal?: McpProposalDetailDto;
}

export const MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL = new UmbModalToken<
  McpProposalReviewModalData,
  McpProposalReviewModalValue
>("Merchello.Mcp.ProposalReview.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
