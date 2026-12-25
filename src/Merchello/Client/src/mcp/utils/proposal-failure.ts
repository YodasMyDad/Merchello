import type { McpProposalDetailDto } from "@mcp/types/mcp.types.js";

/**
 * Why a proposal failed, and what was saved and what was not. Null for a proposal that did not fail.
 */
export function readProposalFailure(proposal: McpProposalDetailDto): string | null {
  if (proposal.status !== "Failed" || !proposal.resultJson) return null;
  try {
    const { error } = JSON.parse(proposal.resultJson) as { error?: unknown };
    return typeof error === "string" && error ? error : null;
  } catch {
    return null;
  }
}
