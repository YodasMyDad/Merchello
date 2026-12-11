import { css } from "@umbraco-cms/backoffice/external/lit";

export const automatePickerStyles = css`
  :host {
    display: block;
    width: 100%;
  }

  .picker-container {
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-2);
    width: 100%;
  }

  uui-select,
  uui-input {
    width: 100%;
  }

  .picker-loading {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-3);
    min-height: 36px;
    color: var(--uui-color-text-alt);
    font-size: var(--uui-type-small-size);
  }

  .picker-error {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--uui-size-space-3);
    padding: var(--uui-size-space-2) var(--uui-size-space-3);
    border: 1px solid var(--uui-color-danger);
    border-radius: var(--uui-border-radius);
    background: color-mix(in srgb, var(--uui-color-danger) 10%, transparent);
    color: var(--uui-color-danger-standalone);
    font-size: var(--uui-type-small-size);
  }

  .picker-hint {
    margin: 0;
    color: var(--uui-color-text-alt);
    font-size: var(--uui-type-small-size);
  }

  .entity-card {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-3);
    padding: var(--uui-size-space-3);
    border: 1px solid var(--uui-color-border);
    border-radius: var(--uui-border-radius);
    background: var(--uui-color-surface);
  }

  .entity-card--warning {
    border-color: var(--uui-color-warning);
    background: color-mix(in srgb, var(--uui-color-warning) 8%, var(--uui-color-surface));
  }

  .entity-card__icon {
    display: flex;
    align-items: center;
    justify-content: center;
    flex-shrink: 0;
    width: 32px;
    height: 32px;
    border-radius: var(--uui-border-radius);
    background: var(--uui-color-surface-alt);
    color: var(--uui-color-text-alt);
  }

  .entity-card__body {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
    flex: 1;
  }

  .entity-card__title-row {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--uui-size-space-2);
  }

  .entity-card__title {
    font-weight: 600;
    color: var(--uui-color-text);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .entity-card__subtitle {
    font-size: var(--uui-type-small-size);
    color: var(--uui-color-text-alt);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .entity-card__actions {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-2);
    flex-shrink: 0;
  }

  .picker-add-button {
    width: 100%;
  }

  .tag-combobox {
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-2);
  }

  .tag-combobox__row {
    display: flex;
    gap: var(--uui-size-space-2);
    align-items: center;
  }

  .tag-combobox__row uui-input,
  .tag-combobox__row uui-select {
    flex: 1;
  }

  .status-swatch {
    display: inline-block;
    width: 10px;
    height: 10px;
    border-radius: 50%;
    flex-shrink: 0;
  }
`;

export const automateModalStyles = css`
  .modal-body {
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-4);
  }

  .toolbar {
    display: flex;
    gap: var(--uui-size-space-3);
    align-items: center;
    flex-wrap: wrap;
  }

  .toolbar uui-input {
    flex: 1;
    min-width: 220px;
  }

  .results-table {
    width: 100%;
  }

  .selection-cell {
    width: 40px;
  }

  .primary-text {
    font-weight: 600;
    color: var(--uui-color-text);
  }

  .secondary-text {
    font-size: var(--uui-type-small-size);
    color: var(--uui-color-text-alt);
  }

  .cell-stack {
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .loading-state {
    display: flex;
    justify-content: center;
    padding: var(--uui-size-layout-2);
  }

  .empty-state {
    margin: 0;
    padding: var(--uui-size-layout-1);
    text-align: center;
    color: var(--uui-color-text-alt);
  }

  .error-banner {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--uui-size-space-3);
    padding: var(--uui-size-space-3);
    border: 1px solid var(--uui-color-danger);
    border-radius: var(--uui-border-radius);
    background: color-mix(in srgb, var(--uui-color-danger) 10%, transparent);
    color: var(--uui-color-danger-standalone);
  }

  .pagination-bar {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--uui-size-space-3);
    padding-block-start: var(--uui-size-space-2);
    font-size: var(--uui-type-small-size);
    color: var(--uui-color-text-alt);
  }

  .pagination-controls {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-2);
  }

  .footer-actions {
    display: flex;
    gap: var(--uui-size-space-2);
    justify-content: flex-end;
  }

  .parent-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--uui-size-space-3);
    padding: var(--uui-size-space-3);
    border: 1px solid var(--uui-color-border);
    border-radius: var(--uui-border-radius);
    background: var(--uui-color-surface-alt);
  }
`;

