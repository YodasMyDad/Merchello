import { LitElement, html, customElement, property } from "@umbraco-cms/backoffice/external/lit";
import {
  getProvidersListHref,
  getProvidersViewHref,
  isProvidersViewPathname,
} from "@shared/utils/navigation.js";

/**
 * Transparently redirects legacy `/edit/providers/view/:pathname` URLs to the dedicated
 * child provider workspace while preserving query parameters (e.g. `?mcpHandoff=`).
 */
@customElement("merchello-providers-legacy-redirect")
export class MerchelloProvidersLegacyRedirectElement extends LitElement {
  @property({ type: String })
  targetView = "";

  override connectedCallback(): void {
    super.connectedCallback();
    const search = typeof window !== "undefined" ? window.location.search : "";
    const targetPath = isProvidersViewPathname(this.targetView)
      ? getProvidersViewHref(this.targetView.toLowerCase() as Parameters<typeof getProvidersViewHref>[0])
      : getProvidersListHref();
    const nextUrl = `${targetPath}${search}`;
    window.history.replaceState({}, "", nextUrl);
    window.dispatchEvent(new PopStateEvent("popstate"));
  }

  override render() {
    return html`<uui-loader-bar></uui-loader-bar>`;
  }
}

export default MerchelloProvidersLegacyRedirectElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-providers-legacy-redirect": MerchelloProvidersLegacyRedirectElement;
  }
}
