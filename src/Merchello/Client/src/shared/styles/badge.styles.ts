import { css } from "@umbraco-cms/backoffice/external/lit";

/**
 * Shared badge styles for status indicators (payment, fulfillment, etc.)
 * Import and spread into component styles: `static styles = [badgeStyles, css\`...\`]`
 */
export const badgeStyles = css`
  :host {
    --merchello-color-warning-status-background: #8a6500;
  }

  .badge {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 2px 8px;
    border-radius: 12px;
    font-size: 0.75rem;
    font-weight: 500;
  }

  /* Payment status badges */
  .badge.paid,
  .badge.positive {
    background: var(--uui-color-positive-standalone);
    color: var(--uui-color-positive-contrast);
  }

  .badge.unpaid,
  .badge.charged-back {
    background: var(--uui-color-danger-standalone);
    color: var(--uui-color-danger-contrast);
  }

  .badge.partial {
    background: var(--merchello-color-warning-status-background, #8a6500);
    color: #fff;
  }

  .badge.awaiting,
  .badge.authorized {
    background: var(--merchello-color-warning-status-background, #8a6500);
    color: #fff;
  }

  .badge.refunded,
  .badge.partially-refunded {
    background: var(--uui-color-text-alt);
    color: var(--uui-color-surface);
  }

  /* Fulfillment status badges */
  .badge.fulfilled {
    background: var(--uui-color-positive-standalone);
    color: var(--uui-color-positive-contrast);
  }

  .badge.unfulfilled,
  .badge.processing,
  .badge.partially-fulfilled,
  .badge.warning {
    background: var(--merchello-color-warning-status-background, #8a6500);
    color: #fff;
  }

  /* Cancellation status badge */
  .badge.cancelled {
    background: var(--uui-color-danger-standalone);
    color: var(--uui-color-danger-contrast);
  }

  /* Generic color badges (for products, etc.) */
  .badge-positive,
  .badge.positive {
    background: var(--uui-color-positive-standalone);
    color: var(--uui-color-positive-contrast);
  }

  .badge-danger,
  .badge.danger {
    background: var(--uui-color-danger-standalone);
    color: var(--uui-color-danger-contrast);
  }

  .badge-warning,
  .badge.warning {
    background: var(--merchello-color-warning-status-background, #8a6500);
    color: #fff;
  }

  .badge-info,
  .badge.info {
    background: var(--uui-color-interactive);
    color: #fff;
  }

  .badge-default,
  .badge.default {
    background: var(--uui-color-text-alt);
    color: #fff;
  }

  /* Return / RMA status badges */
  .badge.return-requested,
  .badge.return-approved,
  .badge.return-in-transit {
    background: var(--uui-color-interactive);
    color: var(--uui-color-selected-contrast, #fff);
  }

  .badge.return-pending,
  .badge.return-received,
  .badge.return-processing {
    background: var(--merchello-color-warning-status-background, #8a6500);
    color: #fff;
  }

  .badge.return-completed {
    background: var(--uui-color-positive-standalone);
    color: var(--uui-color-positive-contrast);
  }

  .badge.return-rejected,
  .badge.return-cancelled {
    background: var(--uui-color-danger-standalone);
    color: var(--uui-color-danger-contrast);
  }
`;
