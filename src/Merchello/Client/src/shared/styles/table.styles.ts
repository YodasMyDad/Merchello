import { css } from "@umbraco-cms/backoffice/external/lit";

/**
 * Shared enterprise data-table styling for UUI <uui-table> components.
 * Eliminates UUI double borders, prevents horizontal clipping inside narrow panes,
 * gives table headers crisp visual separation, and standardizes numeric/action columns.
 */
export const merchelloTableStyles = css`
  .table-container {
    width: 100%;
    max-width: 100%;
    box-sizing: border-box;
    overflow-x: auto;
    background: var(--uui-color-surface);
    border: 1px solid var(--uui-color-border);
    border-radius: var(--uui-border-radius);
  }

  .table-container uui-table,
  uui-table.merchello-table {
    width: 100%;
    border: none;
    border-radius: 0;
    overflow: visible;
    --uui-table-cell-padding: var(--uui-size-space-3) var(--uui-size-space-3);
  }

  .table-container uui-table-head,
  uui-table.merchello-table uui-table-head {
    background-color: var(--uui-color-surface-alt);
  }

  .table-container uui-table-head-cell,
  uui-table.merchello-table uui-table-head-cell {
    white-space: nowrap;
    font-size: 0.78rem;
    font-weight: 600;
    letter-spacing: 0.01em;
    color: var(--uui-color-text-alt);
    border-bottom: 1px solid var(--uui-color-border);
    vertical-align: middle;
  }

  .table-container uui-table-cell,
  uui-table.merchello-table uui-table-cell {
    vertical-align: middle;
  }

  .table-container uui-table-row.clickable,
  uui-table.merchello-table uui-table-row.clickable {
    cursor: pointer;
    transition: background-color 0.12s ease;
  }

  .table-container uui-table-row.clickable:hover,
  uui-table.merchello-table uui-table-row.clickable:hover {
    background-color: var(--uui-color-surface-emphasis);
  }

  .table-container uui-table-row.clickable:focus-visible,
  uui-table.merchello-table uui-table-row.clickable:focus-visible {
    outline: 2px solid var(--uui-color-focus);
    outline-offset: -2px;
  }

  .numeric-col {
    text-align: end;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }

  .nowrap-col {
    white-space: nowrap;
  }

  .actions-col {
    text-align: end;
    white-space: nowrap;
    width: 1%;
  }

  .actions-cell {
    display: inline-flex;
    align-items: center;
    justify-content: flex-end;
    gap: var(--uui-size-space-1);
    white-space: nowrap;
  }

  .sort-btn {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    background: none;
    border: none;
    padding: 0;
    font: inherit;
    color: inherit;
    cursor: pointer;
    white-space: nowrap;
  }

  .sort-btn:hover {
    color: var(--uui-color-text);
  }

  .sort-btn:focus-visible {
    outline: 2px solid var(--uui-color-focus);
    outline-offset: 2px;
    border-radius: 3px;
  }

  .sort-indicator {
    font-size: 0.72rem;
    opacity: 0.8;
  }
`;
