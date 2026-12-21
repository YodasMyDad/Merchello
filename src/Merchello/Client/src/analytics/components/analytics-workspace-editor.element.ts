import { html, css, customElement, nothing, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { MERCHELLO_ANALYTICS_REPORT_WORKSPACE_CONTEXT } from "@analytics/contexts/analytics-report-workspace.context-token.js";
import type { AnalyticsReportDefinition } from "@analytics/types/analytics-report.types.js";
import { getAnalyticsHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-analytics-workspace-editor")
export class MerchelloAnalyticsWorkspaceEditorElement extends UmbLitElement {
  @state()
  private _report?: AnalyticsReportDefinition;

  constructor() {
    super();
    this.consumeContext(MERCHELLO_ANALYTICS_REPORT_WORKSPACE_CONTEXT, (context) => {
      this._report = context?.report;
    });
  }

  override render() {
    const report = this._report;
    const headline = report
      ? localizeTerm(this, report.labelKey, report.fallbackLabel)
      : localizeTerm(this, "merchello_analytics", "Analytics");

    return html`
      <umb-workspace-editor
        headline=${report ? nothing : headline}
        back-path=${report ? getAnalyticsHref() : nothing}
        .enforceNoFooter=${true}>
        ${report
          ? html`<h3 slot="header" class="workspace-header-headline" title=${headline}>${headline}</h3>`
          : nothing}
      </umb-workspace-editor>
    `;
  }

  static override styles = [
    css`
      :host {
        display: block;
        width: 100%;
        height: 100%;
      }

      .workspace-header-headline {
        display: block;
        margin: 0;
        white-space: nowrap;
        overflow: hidden;
        text-overflow: ellipsis;
        min-width: 0;
      }
    `,
  ];
}

export default MerchelloAnalyticsWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-workspace-editor": MerchelloAnalyticsWorkspaceEditorElement;
  }
}
