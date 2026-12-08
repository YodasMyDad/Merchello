export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "modal",
    alias: "Merchello.Mcp.ApiKey.Modal",
    name: "Merchello MCP API Key Modal",
    js: () => import("@mcp/modals/mcp-api-key-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.Mcp.OAuthConsent.Modal",
    name: "Merchello MCP OAuth Consent Modal",
    js: () => import("@mcp/modals/mcp-oauth-consent-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.Mcp.ProposalReview.Modal",
    name: "Merchello MCP Proposal Review Modal",
    js: () => import("@mcp/modals/mcp-proposal-review-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.Mcp.ProviderHandoff.Modal",
    name: "Merchello MCP Provider Handoff Modal",
    js: () => import("@mcp/modals/mcp-provider-handoff-modal.element.js"),
  },
];
