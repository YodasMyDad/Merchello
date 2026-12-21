import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  property,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { WarehousePickupHoursEntryDto } from "@warehouses/types/warehouses.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

export interface LocalPickupChangeDetail {
  allowLocalPickup: boolean;
  expectedReadyTimeLabel: string;
  pickupInstructions: string;
  pickupOperatingHours: WarehousePickupHoursEntryDto[];
}

export function getEffectivePickupHours(
  existing?: WarehousePickupHoursEntryDto[] | null,
): WarehousePickupHoursEntryDto[] {
  const byDay = new Map<number, WarehousePickupHoursEntryDto>();
  for (const entry of existing ?? []) {
    byDay.set(entry.dayOfWeek, entry);
  }
  const dayOrder = [1, 2, 3, 4, 5, 6, 0];
  return dayOrder.map((day) => {
    const found = byDay.get(day);
    if (found) return { ...found };
    const isWeekday = day >= 1 && day <= 5;
    return {
      dayOfWeek: day,
      isOpen: isWeekday,
      openTime: isWeekday ? "09:00" : null,
      closeTime: isWeekday ? "17:00" : null,
    };
  });
}

export function isPickupHoursRangeInvalid(entry: WarehousePickupHoursEntryDto): boolean {
  if (!entry.isOpen) return false;
  const open = (entry.openTime ?? "").trim();
  const close = (entry.closeTime ?? "").trim();
  if (!open || !close) return true;
  return open >= close;
}

@customElement("merchello-local-pickup-editor")
export class MerchelloLocalPickupEditorElement extends UmbElementMixin(LitElement) {
  @property({ type: Boolean }) allowLocalPickup = false;
  @property({ type: String }) expectedReadyTimeLabel = "";
  @property({ type: String }) pickupInstructions = "";
  @property({ attribute: false }) pickupOperatingHours: WarehousePickupHoursEntryDto[] = [];
  @property({ type: Boolean }) disabled = false;
  @property({ type: Boolean }) showValidation = false;

  private _getDayLabel(dayOfWeek: number): string {
    switch (dayOfWeek) {
      case 0:
        return localizeTerm(this, "merchelloCommon_sunday", "Sunday");
      case 1:
        return localizeTerm(this, "merchelloCommon_monday", "Monday");
      case 2:
        return localizeTerm(this, "merchelloCommon_tuesday", "Tuesday");
      case 3:
        return localizeTerm(this, "merchelloCommon_wednesday", "Wednesday");
      case 4:
        return localizeTerm(this, "merchelloCommon_thursday", "Thursday");
      case 5:
        return localizeTerm(this, "merchelloCommon_friday", "Friday");
      case 6:
        return localizeTerm(this, "merchelloCommon_saturday", "Saturday");
      default:
        return "";
    }
  }

  private _emitChange(patch: Partial<LocalPickupChangeDetail>): void {
    const detail: LocalPickupChangeDetail = {
      allowLocalPickup: patch.allowLocalPickup ?? this.allowLocalPickup,
      expectedReadyTimeLabel: patch.expectedReadyTimeLabel ?? this.expectedReadyTimeLabel,
      pickupInstructions: patch.pickupInstructions ?? this.pickupInstructions,
      pickupOperatingHours:
        patch.pickupOperatingHours ?? getEffectivePickupHours(this.pickupOperatingHours),
    };
    this.dispatchEvent(
      new CustomEvent<LocalPickupChangeDetail>("local-pickup-change", {
        detail,
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _handlePickupToggle(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    this._emitChange({
      allowLocalPickup: checked,
      pickupOperatingHours: checked
        ? getEffectivePickupHours(this.pickupOperatingHours)
        : this.pickupOperatingHours,
    });
  }

  private _handlePickupHoursChange(
    dayOfWeek: number,
    patch: Partial<WarehousePickupHoursEntryDto>,
  ): void {
    const current = getEffectivePickupHours(this.pickupOperatingHours);
    const updated = current.map((entry) =>
      entry.dayOfWeek === dayOfWeek ? { ...entry, ...patch } : entry,
    );
    this._emitChange({ pickupOperatingHours: updated });
  }

  private _copyMondayToWeekdays(): void {
    const current = getEffectivePickupHours(this.pickupOperatingHours);
    const monday = current.find((e) => e.dayOfWeek === 1);
    if (!monday) return;
    const updated = current.map((entry) =>
      entry.dayOfWeek >= 1 && entry.dayOfWeek <= 5
        ? {
            ...entry,
            isOpen: monday.isOpen,
            openTime: monday.isOpen ? monday.openTime || "09:00" : null,
            closeTime: monday.isOpen ? monday.closeTime || "17:00" : null,
          }
        : entry,
    );
    this._emitChange({ pickupOperatingHours: updated });
  }

  private _applyMondayToAllOpenDays(): void {
    const current = getEffectivePickupHours(this.pickupOperatingHours);
    const monday = current.find((e) => e.dayOfWeek === 1);
    const openTime = monday?.openTime || "09:00";
    const closeTime = monday?.closeTime || "17:00";
    const updated = current.map((entry) =>
      entry.isOpen ? { ...entry, openTime, closeTime } : entry,
    );
    this._emitChange({ pickupOperatingHours: updated });
  }

  override render() {
    const hours = getEffectivePickupHours(this.pickupOperatingHours);
    const allowPickupLabel = localizeTerm(
      this,
      "merchelloWarehouses_allowLocalPickup",
      "Allow local pickup",
    );

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloWarehouses_localPickupHeadline",
          "Click & Collect (Local Pickup)",
        )}
      >
        <umb-property-layout
          label=${allowPickupLabel}
          description=${localizeTerm(
            this,
            "merchelloWarehouses_allowLocalPickupDescription",
            "Let shoppers select this location at checkout to collect orders in store free of charge.",
          )}
        >
          <uui-toggle
            slot="editor"
            label=${allowPickupLabel}
            .checked=${this.allowLocalPickup}
            ?disabled=${this.disabled}
            @change=${this._handlePickupToggle}
          >
            <uui-visually-hidden>${allowPickupLabel}</uui-visually-hidden>
          </uui-toggle>
        </umb-property-layout>

        ${this.allowLocalPickup
          ? html`
              <umb-property-layout
                label=${localizeTerm(
                  this,
                  "merchelloWarehouses_expectedReadyTime",
                  "Estimated ready time",
                )}
                description=${localizeTerm(
                  this,
                  "merchelloWarehouses_expectedReadyTimeDescription",
                  "Shown to shoppers at checkout (e.g., Usually ready in 2 hours).",
                )}
                orientation="vertical"
              >
                <uui-input
                  slot="editor"
                  label=${localizeTerm(
                    this,
                    "merchelloWarehouses_expectedReadyTime",
                    "Estimated ready time",
                  )}
                  placeholder=${localizeTerm(
                    this,
                    "merchelloWarehouses_expectedReadyTimePlaceholder",
                    "Usually ready in 2 hours",
                  )}
                  .value=${this.expectedReadyTimeLabel || ""}
                  ?disabled=${this.disabled}
                  @input=${(e: Event) =>
                    this._emitChange({
                      expectedReadyTimeLabel: (e.target as HTMLInputElement).value,
                    })}
                >
                </uui-input>
              </umb-property-layout>

              <umb-property-layout
                label=${localizeTerm(
                  this,
                  "merchelloWarehouses_pickupInstructions",
                  "Pickup instructions",
                )}
                description=${localizeTerm(
                  this,
                  "merchelloWarehouses_pickupInstructionsDescription",
                  "Shown on checkout, order status pages, and ready-for-pickup emails (e.g., where to park or what ID to bring).",
                )}
                orientation="vertical"
              >
                <uui-textarea
                  slot="editor"
                  label=${localizeTerm(
                    this,
                    "merchelloWarehouses_pickupInstructions",
                    "Pickup instructions",
                  )}
                  placeholder=${localizeTerm(
                    this,
                    "merchelloWarehouses_pickupInstructionsPlaceholder",
                    "Bring your order confirmation email and photo ID to the main counter.",
                  )}
                  rows="3"
                  .value=${this.pickupInstructions || ""}
                  ?disabled=${this.disabled}
                  @input=${(e: Event) =>
                    this._emitChange({
                      pickupInstructions: (e.target as HTMLTextAreaElement).value,
                    })}
                >
                </uui-textarea>
              </umb-property-layout>

              <umb-property-layout
                label=${localizeTerm(
                  this,
                  "merchelloWarehouses_pickupHours",
                  "Pickup operating hours",
                )}
                description=${localizeTerm(
                  this,
                  "merchelloWarehouses_pickupHoursDescription",
                  "Optional opening hours shown to customers selecting this pickup location.",
                )}
                orientation="vertical"
              >
                <div slot="editor" class="pickup-hours-grid">
                  ${!this.disabled
                    ? html`
                        <div class="pickup-hours-shortcuts">
                          <uui-button
                            look="secondary"
                            compact
                            label=${localizeTerm(
                              this,
                              "merchelloWarehouses_copyMondayToWeekdays",
                              "Copy Monday to Mon–Fri",
                            )}
                            @click=${this._copyMondayToWeekdays}
                          >
                            ${localizeTerm(
                              this,
                              "merchelloWarehouses_copyMondayToWeekdays",
                              "Copy Monday to Mon–Fri",
                            )}
                          </uui-button>
                          <uui-button
                            look="secondary"
                            compact
                            label=${localizeTerm(
                              this,
                              "merchelloWarehouses_applyToAllOpenDays",
                              "Apply Monday hours to all open days",
                            )}
                            @click=${this._applyMondayToAllOpenDays}
                          >
                            ${localizeTerm(
                              this,
                              "merchelloWarehouses_applyToAllOpenDays",
                              "Apply Monday hours to all open days",
                            )}
                          </uui-button>
                        </div>
                      `
                    : nothing}
                  ${hours.map(
                    (entry) => html`
                      <div
                        class="pickup-hours-row ${this.showValidation &&
                        isPickupHoursRangeInvalid(entry)
                          ? "pickup-hours-row--invalid"
                          : ""}"
                      >
                        <span class="pickup-day-label">${this._getDayLabel(entry.dayOfWeek)}</span>
                        <uui-toggle
                          label=${localizeTerm(
                            this,
                            "merchelloWarehouses_pickupDayOpen",
                            "Open on %0%",
                            this._getDayLabel(entry.dayOfWeek),
                          )}
                          .checked=${entry.isOpen}
                          ?disabled=${this.disabled}
                          @change=${(e: Event) => {
                            const isOpen = (e.target as HTMLInputElement).checked;
                            this._handlePickupHoursChange(entry.dayOfWeek, {
                              isOpen,
                              openTime: isOpen ? entry.openTime || "09:00" : null,
                              closeTime: isOpen ? entry.closeTime || "17:00" : null,
                            });
                          }}
                        >
                          ${entry.isOpen
                            ? localizeTerm(this, "merchelloWarehouses_open", "Open")
                            : localizeTerm(this, "merchelloWarehouses_closed", "Closed")}
                        </uui-toggle>
                        ${entry.isOpen
                          ? html`
                              <div class="pickup-time-range">
                                <uui-input
                                  type="time"
                                  label=${localizeTerm(
                                    this,
                                    "merchelloWarehouses_openTime",
                                    "Open time",
                                  )}
                                  .value=${entry.openTime || "09:00"}
                                  ?disabled=${this.disabled}
                                  @input=${(e: Event) =>
                                    this._handlePickupHoursChange(entry.dayOfWeek, {
                                      openTime: (e.target as HTMLInputElement).value,
                                    })}
                                >
                                </uui-input>
                                <span class="pickup-time-sep">&ndash;</span>
                                <uui-input
                                  type="time"
                                  label=${localizeTerm(
                                    this,
                                    "merchelloWarehouses_closeTime",
                                    "Close time",
                                  )}
                                  .value=${entry.closeTime || "17:00"}
                                  ?disabled=${this.disabled}
                                  @input=${(e: Event) =>
                                    this._handlePickupHoursChange(entry.dayOfWeek, {
                                      closeTime: (e.target as HTMLInputElement).value,
                                    })}
                                >
                                </uui-input>
                              </div>
                            `
                          : nothing}
                      </div>
                    `,
                  )}
                </div>
              </umb-property-layout>
            `
          : nothing}

        <slot name="footer"></slot>
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    umb-property-layout uui-input,
    umb-property-layout uui-textarea {
      width: 100%;
    }

    .pickup-hours-grid {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .pickup-hours-shortcuts {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-2);
    }

    .pickup-hours-row {
      display: grid;
      grid-template-columns: 110px 110px 1fr;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2);
      border-bottom: 1px solid var(--uui-color-divider);
      border-radius: var(--uui-border-radius);
    }

    .pickup-hours-row--invalid {
      background: color-mix(in srgb, var(--uui-color-danger) 8%, transparent);
      outline: 1px solid var(--uui-color-danger);
    }

    .pickup-hours-row:last-child {
      border-bottom: none;
    }

    .pickup-day-label {
      font-weight: 600;
      font-size: var(--uui-type-small-size);
    }

    .pickup-time-range {
      display: inline-flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .pickup-time-range uui-input {
      width: 120px;
    }

    .pickup-time-sep {
      color: var(--uui-color-text-alt);
    }

    @media (max-width: 768px) {
      .pickup-hours-row {
        grid-template-columns: 1fr;
        gap: var(--uui-size-space-2);
      }
    }
  `;
}

export default MerchelloLocalPickupEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-local-pickup-editor": MerchelloLocalPickupEditorElement;
  }
}
