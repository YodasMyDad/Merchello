import { describe, expect, it } from "vitest";
import { readProposalFailure } from "@mcp/utils/proposal-failure.js";
import type { McpProposalDetailDto } from "@mcp/types/mcp.types.js";

const proposal = (status: string, resultJson: string | null): McpProposalDetailDto =>
  ({ status, resultJson }) as McpProposalDetailDto;

describe("readProposalFailure", () => {
  it("gives the stored error of a failed proposal with its line breaks", () => {
    expect(readProposalFailure(proposal("Failed", '{"error":"First.\\nSecond."}'))).toBe("First.\nSecond.");
  });

  it.each([
    ["Executed", '{"error":"x"}'],
    ["Failed", null],
    ["Failed", "not json"],
    ["Failed", '{"error":""}'],
    ["Failed", '{"error":{"a":1}}'],
    ["Failed", "null"],
  ])("gives nothing for %s with %s", (status, resultJson) => {
    expect(readProposalFailure(proposal(status, resultJson))).toBeNull();
  });
});
