import { css, customElement, html, LitElement, nothing, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { McpProposalAlertDto, McpProposalChangeItemDto } from "@mcp/types/mcp.types.js";
import "@mcp/components/mcp-long-text.element.js";
import { shortenText } from "@mcp/utils/long-text.js";
import { renderVisibleText } from "@mcp/utils/visible-text.js";
import { visibleTextStyles } from "@mcp/utils/visible-text.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";

const MAX_FIELD_LENGTH = 30;

/**
 * The changes of an AI proposal, complete: what is listed here is what the server applies. A long value is shortened,
 * says so, and opens in full.
 */
@customElement("merchello-mcp-proposal-changes")
export class MerchelloMcpProposalChangesElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false }) changes: McpProposalChangeItemDto[] = [];

  private _operationLabel(operation: string): string {
    switch (operation) {
      case "create":
        return localizeTerm(this, "merchelloMcp_operationCreate", "New");
      case "update":
        return localizeTerm(this, "merchelloMcp_operationUpdate", "Change");
      case "clear":
        return localizeTerm(this, "merchelloMcp_operationClear", "Clear");
      default:
        return operation;
    }
  }

  private _alertText(alert: McpProposalAlertDto): string {
    const detail = alert.detail ?? "";
    switch (alert.code) {
      case "invisibleCharacters":
        return localizeTerm(this, "merchelloMcp_alertInvisibleCharacters", "Contains invisible characters: %0%", detail);
      case "lookalikeCharacters":
        return localizeTerm(
          this,
          "merchelloMcp_alertLookalikeCharacters",
          "Contains characters that can be mistaken for others: %0%",
          detail,
        );
      case "newEmailAddress":
        return localizeTerm(this, "merchelloMcp_alertNewEmailAddress", "New email address: %0%", detail);
      case "longValue":
        return localizeTerm(
          this,
          "merchelloMcp_alertLongValue",
          "Long text of %0% characters. Read it to the end.",
          formatNumber(Number(detail), 0),
        );
      case "manyLines":
        return localizeTerm(
          this,
          "merchelloMcp_alertManyLines",
          "Text of %0% lines. Read it to the end.",
          formatNumber(Number(detail), 0),
        );
      default:
        return detail ? `${alert.code}: ${detail}` : alert.code;
    }
  }

  private _renderValue(value: string | null | undefined, name: string): unknown {
    return value === null || value === undefined || value === ""
      ? html`<em class="not-set">${localizeTerm(this, "merchelloMcp_valueNotSet", "Not set")}</em>`
      : this._renderText(value, name);
  }

  private _renderText(value: string, name: string): unknown {
    return html`<merchello-mcp-long-text .value=${value} .name=${name}></merchello-mcp-long-text>`;
  }

  private _renderCount(): unknown {
    const shortened = this.changes
      .flatMap((change) => [change.entity, change.field, change.oldValue, change.newValue, change.note])
      .filter((text) => text && shortenText(text)).length;
    return html`
      <p class="count" data-testid="proposal-change-count">
        <strong>${localizeTerm(this, "merchelloMcp_changeCount", "Changes in this list: %0%", formatNumber(this.changes.length, 0))}</strong>
        ${shortened > 0
          ? html`<span class="shortened">${localizeTerm(
              this,
              "merchelloMcp_shortenedCount",
              "Long texts that are not shown in full: %0%. Open them before you apply.",
              formatNumber(shortened, 0),
            )}</span>`
          : nothing}
      </p>
    `;
  }

  private _renderChange(change: McpProposalChangeItemDto): unknown {
    const alerts = change.alerts ?? [];
    const before = localizeTerm(this, "merchelloMcp_colBefore", "Before");
    const after = localizeTerm(this, "merchelloMcp_colAfter", "After");
    // The part that tells the buttons of a row apart comes first, because a long record name is cut off
    const nameOf = (part: string): string => `${part}, ${change.field.slice(0, MAX_FIELD_LENGTH)}, ${change.entity}`;
    return html`
      <uui-table-row data-testid="proposal-change">
        <uui-table-cell class="text entity">${this._renderText(change.entity, nameOf(localizeTerm(this, "merchelloMcp_colEntity", "Entity")))}</uui-table-cell>
        <uui-table-cell class="text field">${this._renderText(change.field, nameOf(localizeTerm(this, "merchelloMcp_colField", "Field")))}</uui-table-cell>
        <uui-table-cell>${this._operationLabel(change.operation)}</uui-table-cell>
        <uui-table-cell class="text"><div class="old">${this._renderValue(change.oldValue, nameOf(before))}</div></uui-table-cell>
        <uui-table-cell class="text new">
          <div class="value">${this._renderValue(change.newValue, nameOf(after))}</div>
          ${change.note ? html`<div class="note">${this._renderText(change.note, change.note)}</div>` : nothing}
          ${alerts.length > 0
            ? html`
                <ul class="alerts">
                  ${alerts.map(
                    (alert) => html`
                      <li data-alert=${alert.code}>
                        <uui-icon name="icon-alert" aria-hidden="true"></uui-icon>
                        <span>${renderVisibleText(this, this._alertText(alert))}</span>
                      </li>
                    `,
                  )}
                </ul>
              `
            : nothing}
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  override render(): unknown {
    if (this.changes.length === 0) {
      return html`<p class="empty">${localizeTerm(
        this,
        "merchelloMcp_noDiffEntries",
        "No field-level diff entries provided.",
      )}</p>`;
    }

    const label = localizeTerm(this, "merchelloMcp_proposedChangesHeadline", "Proposed Changes");
    return html`
      ${this._renderCount()}
      <div class="table-container" role="region" aria-label=${label} tabindex="0">
        <uui-table aria-label=${label}>
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colEntity", "Entity")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colField", "Field")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colAction", "Action")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colBefore", "Before")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colAfter", "After")}</uui-table-head-cell>
          </uui-table-head>
          ${this.changes.map((change) => this._renderChange(change))}
        </uui-table>
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    visibleTextStyles,
    css`
      :host {
        display: block;
      }

      .count {
        position: sticky;
        top: 0;
        z-index: 1;
        margin: 0;
        padding: var(--uui-size-space-2) 0;
        background: var(--uui-color-surface);
      }

      .shortened {
        margin-inline-start: var(--uui-size-space-2);
      }

      .table-container:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
      }

      .table-container uui-table-cell {
        vertical-align: top;
      }

      .text {
        min-width: 7rem;
        overflow-wrap: anywhere;
      }

      .field {
        font-family: monospace;
      }

      .old {
        color: var(--uui-color-text-alt);
      }

      .value {
        font-weight: 600;
      }

      .not-set {
        color: var(--uui-color-text-alt);
        font-weight: 400;
      }

      .note {
        margin-top: var(--uui-size-space-1);
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .alerts {
        margin: var(--uui-size-space-2) 0 0;
        padding: 0;
        list-style: none;
        font-size: var(--uui-type-small-size);
      }

      .alerts li {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-2);
        margin-top: var(--uui-size-space-1);
        padding: var(--uui-size-space-1) var(--uui-size-space-2);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 10%, transparent);
      }

      .alerts uui-icon {
        flex: none;
        margin-top: 2px;
      }

      .empty {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }
    `,
  ];
}

export default MerchelloMcpProposalChangesElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mcp-proposal-changes": MerchelloMcpProposalChangesElement;
  }
}
