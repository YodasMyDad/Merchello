import { LitElement, html, customElement } from "@umbraco-cms/backoffice/external/lit";
import { getStoreSettingsHref, getStoreSettingsTabHref } from "@shared/utils/navigation.js";

/**
 * Redirects legacy `/workspace/merchello-root/edit/root?tab=...&mcpProposal=...` URLs
 * to the corresponding Store Settings child workspace (or Config Sync / Search Providers)
 * while preserving `mcpProposal` and `storeId` query parameters.
 */
@customElement("merchello-settings-legacy-redirect")
export class MerchelloSettingsLegacyRedirectElement extends LitElement {
  override connectedCallback(): void {
    super.connectedCallback();
    if (typeof window === "undefined") return;

    const params = new URLSearchParams(window.location.search);
    const tabParam = params.get("tab")?.trim().toLowerCase() ?? "";
    const proposalId = params.get("mcpProposal")?.trim() ?? "";

    const targetTab = proposalId ? "mcp" : tabParam;
    const baseTarget = targetTab ? getStoreSettingsTabHref(targetTab) : getStoreSettingsHref();

    const forwardParams = new URLSearchParams();
    if (proposalId) forwardParams.set("mcpProposal", proposalId);
    const storeId = params.get("storeId")?.trim();
    if (storeId) forwardParams.set("storeId", storeId);

    const qs = forwardParams.toString();
    const nextUrl = qs ? `${baseTarget}?${qs}` : baseTarget;
    window.history.replaceState({}, "", nextUrl);
    window.dispatchEvent(new PopStateEvent("popstate"));
  }

  override render() {
    return html`<uui-loader-bar></uui-loader-bar>`;
  }
}

export default MerchelloSettingsLegacyRedirectElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-settings-legacy-redirect": MerchelloSettingsLegacyRedirectElement;
  }
}
