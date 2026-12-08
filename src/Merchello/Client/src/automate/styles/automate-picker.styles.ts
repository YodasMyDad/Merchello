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

  uui-select {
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
`;
