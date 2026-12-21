import { html, nothing, type TemplateResult } from "lit";
import { ifDefined } from "lit/directives/if-defined.js";

/**
 * Shared field templates for the Light-DOM checkout.
 * Every text / select field in checkout renders through these helpers so label behaviour,
 * error presentation and ARIA wiring stay identical across contact, address and payment forms.
 */

export interface CheckoutFieldBase {
  id: string;
  label: string;
  name?: string;
  autocomplete?: string;
  isRequired?: boolean;
  /** Appended to the label for non-required fields, e.g. "optional". */
  optionalText?: string;
  error?: string;
  hint?: string;
  isDisabled?: boolean;
  onBlur?: (event: FocusEvent) => void;
  onFocus?: (event: FocusEvent) => void;
}

export interface CheckoutTextFieldOptions extends CheckoutFieldBase {
  value: string;
  type?: "text" | "email" | "tel" | "password" | "date";
  inputmode?: "text" | "email" | "tel" | "numeric" | "search";
  /** Example shown only while the field is focused and empty. */
  placeholder?: string;
  autocapitalize?: "off" | "none" | "words" | "characters" | "sentences";
  spellcheck?: boolean;
  enterkeyhint?: "next" | "done" | "go" | "search" | "send";
  min?: string;
  max?: string;
  isValid?: boolean;
  /** Content rendered inside the field at the inline end (e.g. Show/Hide password, spinner). */
  trailing?: TemplateResult | typeof nothing;
  onInput: (event: Event) => void;
  /** Fires when the value is committed (used by date inputs, where input fires for partial edits). */
  onChange?: (event: Event) => void;
  onKeydown?: (event: KeyboardEvent) => void;
}

export interface CheckoutSelectFieldOptions extends CheckoutFieldBase {
  value: string;
  options: TemplateResult | TemplateResult[];
  onChange: (event: Event) => void;
}

const errorIcon = html`
  <svg viewBox="0 0 20 20" fill="currentColor" aria-hidden="true">
    <path
      fill-rule="evenodd"
      d="M18 10a8 8 0 11-16 0 8 8 0 0116 0zm-8-5a.75.75 0 01.75.75v4.5a.75.75 0 01-1.5 0v-4.5A.75.75 0 0110 5zm0 10a1 1 0 100-2 1 1 0 000 2z"
      clip-rule="evenodd"
    />
  </svg>
`;

/** Inline field error. Linked from the control via aria-describedby; announced once by the engine's live region. */
export function renderFieldError(id: string, message: string | undefined | null): TemplateResult | typeof nothing {
  if (!message) return nothing;
  return html`<p id=${id} class="checkout-field-error">${errorIcon}<span>${message}</span></p>`;
}

function describedBy(o: CheckoutFieldBase): string | undefined {
  const ids: string[] = [];
  // The hint is replaced by the error while one is shown, so only reference what is actually rendered.
  if (o.error) ids.push(`${o.id}-error`);
  else if (o.hint) ids.push(`${o.id}-hint`);
  return ids.length > 0 ? ids.join(" ") : undefined;
}

function labelText(o: CheckoutFieldBase): string {
  return !o.isRequired && o.optionalText ? `${o.label} (${o.optionalText})` : o.label;
}

export function renderTextField(o: CheckoutTextFieldOptions): TemplateResult {
  const hasTrailing = Boolean(o.trailing && o.trailing !== nothing);
  return html`
    <div>
      <div class="checkout-field">
        <input
          id=${o.id}
          name=${ifDefined(o.name)}
          type=${o.type ?? "text"}
          class="checkout-field-input ${hasTrailing ? "checkout-field-input--trailing" : ""} ${o.isValid
            ? "checkout-field-input--valid"
            : ""}"
          .value=${o.value}
          placeholder=${o.type === "date" ? nothing : o.placeholder || " "}
          autocomplete=${ifDefined(o.autocomplete)}
          inputmode=${ifDefined(o.inputmode)}
          autocapitalize=${ifDefined(o.autocapitalize)}
          spellcheck=${ifDefined(o.spellcheck === undefined ? undefined : o.spellcheck ? "true" : "false")}
          enterkeyhint=${ifDefined(o.enterkeyhint)}
          min=${ifDefined(o.min)}
          max=${ifDefined(o.max)}
          ?required=${Boolean(o.isRequired)}
          ?disabled=${Boolean(o.isDisabled)}
          aria-required=${o.isRequired ? "true" : "false"}
          aria-invalid=${o.error ? "true" : "false"}
          aria-describedby=${ifDefined(describedBy(o))}
          @input=${o.onInput}
          @change=${o.onChange ?? nothing}
          @blur=${o.onBlur ?? nothing}
          @focus=${o.onFocus ?? nothing}
          @keydown=${o.onKeydown ?? nothing}
        />
        <label for=${o.id} class="checkout-field-label">${labelText(o)}</label>
        ${hasTrailing ? html`<div class="checkout-field-trailing">${o.trailing}</div>` : nothing}
      </div>
      ${renderFieldError(`${o.id}-error`, o.error)}
      ${o.hint && !o.error
        ? html`<p id="${o.id}-hint" class="checkout-field-hint ${o.isValid ? "checkout-text-success font-medium" : ""}">${o.hint}</p>`
        : nothing}
    </div>
  `;
}

/**
 * The one dropdown chevron in checkout. Every select renders it (floating-label selects through
 * renderSelectField, static-label selects inside a .checkout-select wrapper) so none shows the browser's native arrow.
 */
export const selectChevronIcon: TemplateResult = html`
  <svg class="checkout-field-chevron" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
    <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M19 9l-7 7-7-7"></path>
  </svg>
`;

export function renderSelectField(o: CheckoutSelectFieldOptions): TemplateResult {
  return html`
    <div>
      <div class="checkout-field">
        <select
          id=${o.id}
          name=${ifDefined(o.name)}
          class="checkout-field-input"
          .value=${o.value}
          autocomplete=${ifDefined(o.autocomplete)}
          ?required=${Boolean(o.isRequired)}
          ?disabled=${Boolean(o.isDisabled)}
          aria-required=${o.isRequired ? "true" : "false"}
          aria-invalid=${o.error ? "true" : "false"}
          aria-describedby=${ifDefined(describedBy(o))}
          @change=${o.onChange}
          @blur=${o.onBlur ?? nothing}
          @focus=${o.onFocus ?? nothing}
        >
          ${o.options}
        </select>
        <label for=${o.id} class="checkout-field-label">${labelText(o)}</label>
        ${selectChevronIcon}
      </div>
      ${renderFieldError(`${o.id}-error`, o.error)}
      ${o.hint && !o.error ? html`<p id="${o.id}-hint" class="checkout-field-hint">${o.hint}</p>` : nothing}
    </div>
  `;
}

export const spinnerIcon = (sizeClass = "h-5 w-5"): TemplateResult => html`
  <svg class="animate-spin ${sizeClass}" viewBox="0 0 24 24" aria-hidden="true">
    <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
    <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
  </svg>
`;

export const noticeIcons = {
  info: html`
    <svg fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
      <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M13 16h-1v-4h-1m1-4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z"></path>
    </svg>
  `,
  success: html`
    <svg fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
      <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M9 12l2 2 4-4m6 2a9 9 0 11-18 0 9 9 0 0118 0z"></path>
    </svg>
  `,
  warning: html`
    <svg fill="currentColor" viewBox="0 0 20 20" aria-hidden="true">
      <path
        fill-rule="evenodd"
        d="M8.485 2.495c.673-1.167 2.357-1.167 3.03 0l6.28 10.875c.673 1.167-.168 2.625-1.516 2.625H3.72c-1.347 0-2.189-1.458-1.515-2.625L8.485 2.495zM10 6a.75.75 0 01.75.75v3.5a.75.75 0 01-1.5 0v-3.5A.75.75 0 0110 6zm0 9a1 1 0 100-2 1 1 0 000 2z"
        clip-rule="evenodd"
      />
    </svg>
  `,
  error: html`
    <svg fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
      <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M12 8v4m0 4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z"></path>
    </svg>
  `,
} as const;
