import { css } from "@umbraco-cms/backoffice/external/lit";

/**
 * Shared Umbraco-native styles for tree-root Overview hubs
 * (Store Settings Overview & Providers Overview).
 */
export const overviewHubStyles = css`
  :host {
    display: block;
    height: 100%;
    box-sizing: border-box;
  }

  .hub-container {
    padding: var(--uui-size-layout-1);
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-5);
    width: 100%;
    box-sizing: border-box;
  }

  .hub-intro {
    margin: 0 0 var(--uui-size-space-4) 0;
    color: var(--uui-color-text-alt);
    font-size: var(--uui-type-default-size);
    line-height: 1.5;
  }

  .hub-grid {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(290px, 1fr));
    gap: var(--uui-size-space-4);
  }

  .hub-card {
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-3);
    padding: var(--uui-size-space-4);
    background: var(--uui-color-surface);
    border: 1px solid var(--uui-color-border);
    border-radius: var(--uui-border-radius);
    color: var(--uui-color-text);
    text-decoration: none;
    text-align: start;
    transition:
      border-color 120ms ease,
      background-color 120ms ease,
      box-shadow 120ms ease;
    box-sizing: border-box;
  }

  .hub-card:hover {
    border-color: var(--uui-color-interactive);
    background: var(--uui-color-surface-emphasis);
    box-shadow: var(--uui-shadow-depth-1);
  }

  .hub-card:focus-visible {
    outline: 2px solid var(--uui-color-focus);
    outline-offset: 2px;
  }

  .hub-card-header {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-3);
  }

  .hub-card-icon {
    width: 36px;
    height: 36px;
    border-radius: var(--uui-border-radius);
    display: flex;
    align-items: center;
    justify-content: center;
    flex-shrink: 0;
    background: color-mix(in srgb, var(--uui-color-interactive) 10%, transparent);
    color: var(--uui-color-interactive);
    font-size: 1.15rem;
  }

  .hub-card-title-group {
    flex: 1;
    min-width: 0;
  }

  .hub-card-title {
    margin: 0;
    font-size: 0.95rem;
    font-weight: 700;
    color: var(--uui-color-text);
    line-height: 1.3;
  }

  .hub-card-arrow {
    flex-shrink: 0;
    color: var(--uui-color-text-alt);
    font-size: 0.85rem;
    transition: transform 120ms ease, color 120ms ease;
  }

  .hub-card:hover .hub-card-arrow {
    color: var(--uui-color-interactive);
    transform: translateX(2px);
  }

  .hub-card-description {
    margin: 0;
    color: var(--uui-color-text-alt);
    font-size: 0.85rem;
    line-height: 1.45;
    flex: 1;
  }

  .hub-card-footer {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--uui-size-space-2);
    padding-top: var(--uui-size-space-2);
    border-top: 1px solid var(--uui-color-divider, var(--uui-color-border));
    min-height: 24px;
  }

  .hub-summary-text {
    font-size: 0.8rem;
    color: var(--uui-color-text-alt);
  }

  .hub-loading-dot {
    font-size: 0.78rem;
    color: var(--uui-color-text-alt);
  }

  .hub-store-banner {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: var(--uui-size-space-4);
    padding: var(--uui-size-space-3) var(--uui-size-space-4);
    background: var(--uui-color-surface);
    border: 1px solid var(--uui-color-border);
    border-radius: var(--uui-border-radius);
  }

  .hub-store-banner-left {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-3);
    min-width: 0;
  }

  .hub-store-banner-icon {
    width: 34px;
    height: 34px;
    border-radius: var(--uui-border-radius);
    display: flex;
    align-items: center;
    justify-content: center;
    flex-shrink: 0;
    background: color-mix(in srgb, var(--uui-color-interactive) 10%, transparent);
    color: var(--uui-color-interactive);
  }

  .hub-store-banner-copy {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
  }

  .hub-store-banner-kicker {
    font-size: 0.7rem;
    font-weight: 700;
    letter-spacing: 0.05em;
    text-transform: uppercase;
    color: var(--uui-color-text-alt);
  }

  .hub-store-banner-title {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--uui-size-space-2);
  }

  .hub-store-banner-actions {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--uui-size-space-2);
  }

  .hub-store-key {
    font-size: 0.78rem;
    padding: 1px 6px;
    border-radius: var(--uui-border-radius);
    background: var(--uui-color-surface-emphasis);
    border: 1px solid var(--uui-color-border);
  }

  .hub-store-picker-grid {
    display: grid;
    gap: var(--uui-size-space-3);
  }

  .hub-store-picker-card {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--uui-size-space-4);
    padding: var(--uui-size-space-4);
    border: 1px solid var(--uui-color-border);
    border-radius: var(--uui-border-radius);
    background: var(--uui-color-surface);
  }

  .hub-store-picker-meta {
    display: flex;
    flex-direction: column;
    gap: var(--uui-size-space-1);
    min-width: 0;
  }

  .hub-store-picker-title {
    display: flex;
    align-items: center;
    gap: var(--uui-size-space-2);
    flex-wrap: wrap;
  }

  .hub-store-picker-sub {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--uui-size-space-2);
    font-size: var(--uui-type-small-size);
    color: var(--uui-color-text-alt);
  }
`;
