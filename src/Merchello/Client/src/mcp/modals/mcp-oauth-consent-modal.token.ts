import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface McpOAuthConsentModalData {
  requestId: string;
}

export interface McpOAuthConsentModalValue {
  approved?: boolean;
  redirectUrl?: string;
}

export const MERCHELLO_MCP_OAUTH_CONSENT_MODAL = new UmbModalToken<
  McpOAuthConsentModalData,
  McpOAuthConsentModalValue
>("Merchello.Mcp.OAuthConsent.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
