import { css } from "@umbraco-cms/backoffice/external/lit";

export const analyticsReportStyles = css`
  :host {
    display: block;
  }

  .report-stack {
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-4);
  }

  .summary-strip {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(170px, 1fr));
    gap: var(--uui-size-space-3);
  }

  .summary-card {
    background: var(--uui-color-surface);
    border: 1px solid var(--uui-color-border);
    border-radius: var(--uui-border-radius);
    padding: var(--uui-size-space-4);
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-1);
  }

  .summary-label {
    font-size: var(--uui-type-small-size);
    color: var(--uui-color-text-alt);
  }

  .summary-value {
    font-size: var(--uui-type-h4-size);
    font-weight: 700;
    font-variant-numeric: tabular-nums;
    color: var(--uui-color-text);
  }

  .summary-value.positive {
    color: var(--uui-color-positive-standalone);
  }

  .summary-value.negative {
    color: var(--uui-color-danger-standalone);
  }

  .summary-sub {
    font-size: var(--uui-type-small-size);
    color: var(--uui-color-text-alt);
  }

  .toolbar {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-3);
    flex-wrap: wrap;
    margin-bottom: var(--uui-size-space-4);
  }

  .segmented-buttons {
    display: flex;
    gap: var(--uui-size-space-2);
    flex-wrap: wrap;
  }

  .dimension-groups {
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-3);
    width: 100%;
  }

  .dimension-group {
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-2);
  }

  .dimension-group-label {
    font-size: var(--uui-type-small-size);
    font-weight: 600;
    color: var(--uui-color-text-alt);
    text-transform: uppercase;
    letter-spacing: 0.04em;
  }

  merchello-pagination {
    margin-top: var(--uui-size-space-2);
  }

  .toolbar-search {
    min-width: 220px;
    flex: 1 1 220px;
    max-width: 340px;
  }

  .toolbar-select {
    min-width: 160px;
  }

  .state-box {
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    gap: var(--uui-size-space-3);
    padding: var(--uui-size-space-6);
    color: var(--uui-color-text-alt);
    text-align: center;
  }

  .primary-text {
    font-weight: 600;
    color: var(--uui-color-text);
  }

  .secondary-text {
    font-size: var(--uui-type-small-size);
    color: var(--uui-color-text-alt);
  }

  .status-pill {
    display: inline-flex;
    align-items: center;
    padding: 2px 8px;
    border-radius: 12px;
    font-size: 0.75rem;
    font-weight: 600;
    white-space: nowrap;
  }

  .status-pill.positive {
    color: var(--uui-color-positive-standalone);
    background: color-mix(in srgb, var(--uui-color-positive) 14%, transparent);
  }

  .status-pill.warning {
    color: #fff;
    background: var(--merchello-color-warning-status-background, #8a6500);
  }

  .status-pill.danger {
    color: var(--uui-color-danger-standalone);
    background: color-mix(in srgb, var(--uui-color-danger) 14%, transparent);
  }

  .status-pill.info {
    color: var(--uui-color-interactive);
    background: color-mix(in srgb, var(--uui-color-interactive) 12%, transparent);
  }

  .status-pill.neutral {
    color: var(--uui-color-text-alt);
    background: var(--uui-color-surface-alt);
  }

  .variance-positive {
    color: var(--uui-color-positive-standalone);
    font-weight: 600;
  }

  .variance-negative {
    color: var(--uui-color-danger-standalone);
    font-weight: 600;
  }

  .pagination-bar {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding-top: var(--uui-size-space-3);
    font-size: var(--uui-type-small-size);
    color: var(--uui-color-text-alt);
    flex-wrap: wrap;
    gap: var(--uui-size-space-2);
  }

  .pagination-buttons {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-2);
  }

  .entity-link {
    color: var(--uui-color-interactive);
    font-weight: 600;
    text-decoration: none;
  }

  .entity-link:hover {
    color: var(--uui-color-interactive-emphasis);
    text-decoration: underline;
  }

  .entity-link:focus-visible {
    outline: 2px solid var(--uui-color-focus);
    outline-offset: 2px;
    border-radius: 2px;
  }

  .totals-row {
    background: var(--uui-color-surface-alt);
    font-weight: 700;
    border-top: 2px solid var(--uui-color-border-standalone, var(--uui-color-border));
  }

  .totals-row uui-table-cell {
    font-weight: 700;
  }

  .info-hint {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-2);
    padding: var(--uui-size-space-2) var(--uui-size-space-3);
    margin-bottom: var(--uui-size-space-3);
    border-radius: var(--uui-border-radius);
    background: var(--uui-color-surface-alt);
    color: var(--uui-color-text-alt);
    font-size: var(--uui-type-small-size);
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    padding: 0;
    margin: -1px;
    overflow: hidden;
    clip: rect(0, 0, 0, 0);
    white-space: nowrap;
    border: 0;
  }
`;
