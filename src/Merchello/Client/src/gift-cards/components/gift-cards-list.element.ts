import { LitElement, html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatCalendarDay, formatCurrency, formatDateTime, formatShortDate } from "@shared/utils/formatting.js";
import {
  getCustomerDetailHref,
  getOrderDetailHref,
  getReturnDetailHref,
} from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  localizeGiftCardTransactionType,
  localizeGiftCardType,
  normalizeGiftCardStatus,
  normalizeGiftCardType,
  type BulkGenerateGiftCardsResultDto,
  type GiftCardDetailDto,
  type GiftCardListItemDto,
} from "@gift-cards/types/gift-card.types.js";
import { MERCHELLO_CUSTOMER_PICKER_MODAL } from "@customers/modals/customer-picker-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { getActiveStoreId } from "@stores/services/active-store.store.js";
import type { PageChangeEventDetail } from "@shared/types/pagination.types.js";
import type { SelectOption } from "@shared/types/index.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-status-badge.element.js";
import "@shared/components/merchello-empty-state.element.js";
import "@extensions/components/merchello-extension-slots.element.js";

function escapeCsvCell(value: string | number | null | undefined): string {
  const raw = String(value ?? "");
  const safe = /^[=+\-@\t\r]/.test(raw) ? `'${raw}` : raw;
  if (/[",\r\n]/.test(safe)) {
    return `"${safe.replace(/"/g, '""')}"`;
  }
  return safe;
}

function parseCardTypeQueryParam(raw: string | null): "" | "1" | "2" | "3" {
  if (!raw) return "";
  const normalized = raw.trim().toLowerCase();
  if (normalized === "1" || normalized === "digital") return "1";
  if (normalized === "2" || normalized === "physical") return "2";
  if (normalized === "3" || normalized === "storecredit" || normalized === "store_credit" || normalized === "store-credit") {
    return "3";
  }
  return "";
}

@customElement("merchello-gift-cards-list")
export class MerchelloGiftCardsListElement extends UmbElementMixin(LitElement) {
  @state() private _items: GiftCardListItemDto[] = [];
  @state() private _selectedIds: string[] = [];
  @state() private _selectedCard: GiftCardDetailDto | null = null;
  @state() private _oneTimePin: string | null = null;
  @state() private _bulkGeneratedResult: BulkGenerateGiftCardsResultDto | null = null;
  @state() private _isLoading = true;
  @state() private _isBusy = false;
  @state() private _errorMessage: string | null = null;
  @state() private _search = "";
  @state() private _statusFilter = "";
  @state() private _cardTypeFilter: "" | "1" | "2" | "3" = "";
  @state() private _customerIdFilter = "";
  @state() private _page = 1;
  @state() private _totalItems = 0;
  @state() private _totalPages = 1;
  private readonly _pageSize = 25;
  @state() private _showIssueForm = false;
  @state() private _showBulkForm = false;

  // Issue single card / store credit form state
  @state() private _issueCardType: "1" | "2" | "3" = "1";
  @state() private _issueBalance = "50";
  @state() private _issueCustomerId: string | null = null;
  @state() private _issueCustomerLabel = "";
  @state() private _issueEmail = "";
  @state() private _issueName = "";
  @state() private _issueMessage = "";
  @state() private _issueGeneratePin = false;
  @state() private _issueActivateNow = true;
  @state() private _issueReloadable = false;

  // Bulk generate state
  @state() private _bulkCount = "10";
  @state() private _bulkBalance = "25";
  @state() private _bulkBatch = "";
  @state() private _bulkGeneratePin = false;
  @state() private _bulkReloadable = false;

  // Reload / adjust state
  @state() private _reloadAmount = "25";
  @state() private _adjustAmount = "";
  @state() private _adjustReason = "";

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #loadRequestId = 0;
  #selectRequestId = 0;
  #searchTimer: number | null = null;
  private readonly _onStoreChanged = () => {
    this.#selectRequestId++;
    this._selectedCard = null;
    this._selectedIds = [];
    this._items = [];
    this._customerIdFilter = "";
    this._page = 1;
    this._totalItems = 0;
    this._totalPages = 1;
    this._oneTimePin = null;
    this._bulkGeneratedResult = null;
    this._errorMessage = null;
    void this._loadGiftCards();
  };

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    const params = new URLSearchParams(window.location.search);
    const initialSearch = params.get("search");
    if (initialSearch) {
      this._search = initialSearch;
    }
    const initialCardType = parseCardTypeQueryParam(params.get("cardType"));
    if (initialCardType) {
      this._cardTypeFilter = initialCardType;
    }
    const initialCustomerId = params.get("customerId")?.trim();
    if (initialCustomerId) {
      this._customerIdFilter = initialCustomerId;
    }
    const initialCardId = params.get("giftCardId") ?? params.get("id");
    window.addEventListener("merchello:store-changed", this._onStoreChanged);
    void this._loadGiftCards();
    if (initialCardId) {
      void this._selectCard(initialCardId);
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:store-changed", this._onStoreChanged);
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
  }

  private get _canManage(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.giftCardsManage);
  }

  private get _canViewCodes(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.giftCardsViewCodes);
  }

  private _scheduleSearch(): void {
    this._page = 1;
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
    }
    this.#searchTimer = window.setTimeout(() => {
      this.#searchTimer = null;
      void this._loadGiftCards();
    }, 250);
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    if (e.detail.page === this._page) return;
    this._page = e.detail.page;
    this._selectedIds = [];
    void this._loadGiftCards();
  }

  private async _loadGiftCards(isPageStepBack = false): Promise<void> {
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;
    try {
      const { data, error } = await MerchelloApi.getGiftCards({
        search: this._search.trim() || undefined,
        status: this._statusFilter ? Number(this._statusFilter) : undefined,
        cardType: this._cardTypeFilter ? Number(this._cardTypeFilter) : undefined,
        customerId: this._customerIdFilter || undefined,
        page: this._page,
        pageSize: this._pageSize,
      });
      if (!this.isConnected || requestId !== this.#loadRequestId) return;
      if (error) {
        this._errorMessage = error.message || localizeTerm(this, "merchelloGiftCards_unableToLoadList", "Failed to load gift cards.");
        this.#notificationContext?.peek("danger", {
          data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
        });
        return;
      }
      this._items = data?.items ?? [];
      this._totalItems = data?.totalItems ?? this._items.length;
      this._totalPages = data?.totalPages ?? Math.max(1, Math.ceil(this._totalItems / this._pageSize));

      // The server does not clamp the page: when the current page was emptied (e.g. its last card left the
      // active status filter) but cards remain, step back once to the last page that still has rows.
      if (!isPageStepBack && this._items.length === 0 && this._page > 1 && this._totalItems > 0) {
        this._page = Math.max(1, Math.min(this._totalPages, this._page - 1));
        this._selectedIds = [];
        await this._loadGiftCards(true);
      }
    } finally {
      if (this.isConnected && requestId === this.#loadRequestId) {
        this._isLoading = false;
      }
    }
  }

  private async _selectCard(id: string): Promise<void> {
    const requestId = ++this.#selectRequestId;
    this._isBusy = true;
    this._oneTimePin = null;
    try {
      const { data, error } = await MerchelloApi.getGiftCard(id);
      if (!this.isConnected || requestId !== this.#selectRequestId) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message: error?.message ?? localizeTerm(this, "merchelloGiftCards_unableToLoad", "Unable to load gift card."),
          },
        });
        return;
      }
      this._selectedCard = data;
    } finally {
      if (this.isConnected && requestId === this.#selectRequestId) {
        this._isBusy = false;
      }
    }
  }

  private _toggleSelectedId(id: string, checked: boolean): void {
    if (checked) {
      this._selectedIds = this._selectedIds.includes(id) ? this._selectedIds : [...this._selectedIds, id];
    } else {
      this._selectedIds = this._selectedIds.filter((x) => x !== id);
    }
  }

  private async _openIssueCustomerPicker(): Promise<void> {
    if (!this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_PICKER_MODAL, {
      data: {
        multiSelect: false,
      },
    });
    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected || !result?.selectedCustomerIds?.length) return;

    const pickedCustomer = result.selectedCustomers?.[0];
    this._issueCustomerId = result.selectedCustomerIds[0];
    if (pickedCustomer) {
      const fullName = [pickedCustomer.firstName, pickedCustomer.lastName].filter(Boolean).join(" ").trim();
      this._issueCustomerLabel = fullName
        ? `${fullName} (${pickedCustomer.email})`
        : pickedCustomer.email;
      if (!this._issueEmail.trim() && pickedCustomer.email) {
        this._issueEmail = pickedCustomer.email;
      }
      if (!this._issueName.trim() && fullName) {
        this._issueName = fullName;
      }
    } else {
      this._issueCustomerLabel = localizeTerm(this, "merchelloGiftCards_selectedCustomer", "Selected customer");
    }
  }

  private _clearIssueCustomer(): void {
    this._issueCustomerId = null;
    this._issueCustomerLabel = "";
  }

  private async _handleIssueCard(): Promise<void> {
    if (this._isBusy) return;
    const balance = Number(this._issueBalance);
    if (!Number.isFinite(balance) || balance <= 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloGiftCards_validation", "Validation"),
          message: localizeTerm(this, "merchelloGiftCards_validationInitialBalance", "Initial balance must be greater than zero."),
        },
      });
      return;
    }
    const cardType = Number(this._issueCardType) as 1 | 2 | 3;
    if (cardType === 3 && !this._issueCustomerId && !this._issueEmail.trim()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloGiftCards_validation", "Validation"),
          message: localizeTerm(
            this,
            "merchelloGiftCards_validationStoreCreditCustomer",
            "Select a customer or enter a recipient email when issuing store credit.",
          ),
        },
      });
      return;
    }
    this._isBusy = true;
    try {
      const { data, error } = await MerchelloApi.createGiftCard({
        initialBalance: balance,
        cardType,
        issuedToCustomerId: this._issueCustomerId || null,
        recipientEmail: this._issueEmail.trim() || null,
        recipientName: this._issueName.trim() || null,
        personalMessage: this._issueMessage.trim() || null,
        generatePin: cardType === 3 ? false : this._issueGeneratePin,
        activateImmediately: this._issueActivateNow,
        isReloadable: this._issueReloadable,
      });
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloGiftCards_issueFailed", "Failed to issue gift card"),
            message: error?.message ?? localizeTerm(this, "merchelloGiftCards_unknownError", "Unknown error"),
          },
        });
        return;
      }
      this._oneTimePin = data.generatedPin ?? null;
      this.#notificationContext?.peek("positive", {
        data: {
          headline:
            cardType === 3
              ? localizeTerm(this, "merchelloGiftCards_storeCreditIssuedHeadline", "Store credit issued")
              : localizeTerm(this, "merchelloGiftCards_issuedHeadline", "Gift card issued"),
          message: data.generatedPin
            ? localizeTerm(
                this,
                "merchelloGiftCards_issuedWithPinMessage",
                "Code: %0% (PIN: %1% — shown once)",
                data.code ?? data.maskedCode,
                data.generatedPin,
              )
            : localizeTerm(this, "merchelloGiftCards_issuedMessage", "Code: %0%", data.code ?? data.maskedCode),
        },
      });
      this._showIssueForm = false;
      this._issueCustomerId = null;
      this._issueCustomerLabel = "";
      this._issueEmail = "";
      this._issueName = "";
      this._issueMessage = "";
      this._issueReloadable = false;
      this._selectedCard = data;
      await this._loadGiftCards();
    } finally {
      this._isBusy = false;
    }
  }

  private async _handleBulkGenerate(): Promise<void> {
    if (this._isBusy) return;
    const count = Number(this._bulkCount);
    const balance = Number(this._bulkBalance);
    if (!Number.isFinite(count) || count < 1 || !Number.isFinite(balance) || balance <= 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloGiftCards_validation", "Validation"),
          message: localizeTerm(
            this,
            "merchelloGiftCards_validationBulk",
            "Enter a valid card count (at least 1) and positive initial balance.",
          ),
        },
      });
      return;
    }
    this._isBusy = true;
    try {
      const { data, error } = await MerchelloApi.bulkGenerateGiftCards({
        count,
        initialBalance: balance,
        batchNumber: this._bulkBatch.trim() || null,
        generatePin: this._bulkGeneratePin,
        activateImmediately: true,
        isReloadable: this._bulkReloadable,
      });
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloGiftCards_bulkFailed", "Bulk generation failed"),
            message: error?.message ?? localizeTerm(this, "merchelloGiftCards_unknownError", "Unknown error"),
          },
        });
        return;
      }
      this._bulkGeneratedResult = data;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloGiftCards_batchGeneratedHeadline", "Batch generated"),
          message: localizeTerm(
            this,
            "merchelloGiftCards_batchGeneratedMessage",
            "Created %0% gift cards in batch %1%.",
            data.generatedCount,
            data.batchNumber,
          ),
        },
      });
      this._showBulkForm = false;
      this._bulkReloadable = false;
      await this._loadGiftCards();
    } finally {
      this._isBusy = false;
    }
  }

  private async _handleReload(): Promise<void> {
    if (this._isBusy || !this._selectedCard) return;
    const amount = Number(this._reloadAmount);
    if (!Number.isFinite(amount) || amount <= 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloGiftCards_validation", "Validation"),
          message: localizeTerm(this, "merchelloGiftCards_validationReloadAmount", "Reload amount must be greater than zero."),
        },
      });
      return;
    }
    this._isBusy = true;
    try {
      const { data, error } = await MerchelloApi.reloadGiftCard(this._selectedCard.id, {
        amount,
        description: localizeTerm(this, "merchelloGiftCards_backofficeReloadDescription", "Backoffice reload"),
      });
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloGiftCards_reloadFailed", "Reload failed"),
            message: error?.message ?? localizeTerm(this, "merchelloGiftCards_unknownError", "Unknown error"),
          },
        });
        return;
      }
      this._selectedCard = data;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloGiftCards_balanceReloadedHeadline", "Balance reloaded"),
          message: localizeTerm(this, "merchelloGiftCards_balanceReloadedMessage", "Gift card balance updated."),
        },
      });
      await this._loadGiftCards();
    } finally {
      this._isBusy = false;
    }
  }

  private async _handleAdjust(): Promise<void> {
    if (this._isBusy || !this._selectedCard) return;
    const deltaAmount = Number(this._adjustAmount);
    if (!Number.isFinite(deltaAmount) || deltaAmount === 0 || !this._adjustReason.trim()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloGiftCards_validation", "Validation"),
          message: localizeTerm(this, "merchelloGiftCards_validationAdjust", "Provide a non-zero adjustment amount and a reason."),
        },
      });
      return;
    }
    this._isBusy = true;
    try {
      const { data, error } = await MerchelloApi.adjustGiftCardBalance(this._selectedCard.id, {
        deltaAmount,
        reason: this._adjustReason.trim(),
      });
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloGiftCards_adjustFailed", "Adjustment failed"),
            message: error?.message ?? localizeTerm(this, "merchelloGiftCards_unknownError", "Unknown error"),
          },
        });
        return;
      }
      this._selectedCard = data;
      this._adjustAmount = "";
      this._adjustReason = "";
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloGiftCards_balanceAdjustedHeadline", "Balance adjusted"),
          message: localizeTerm(this, "merchelloGiftCards_balanceAdjustedMessage", "Gift card adjustment recorded."),
        },
      });
      await this._loadGiftCards();
    } finally {
      this._isBusy = false;
    }
  }

  private async _handleRevealCode(): Promise<void> {
    if (this._isBusy || !this._selectedCard) return;
    const cardId = this._selectedCard.id;
    this._isBusy = true;
    try {
      const { data, error } = await MerchelloApi.revealGiftCardCode(cardId);
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloGiftCards_revealCodeFailed", "The code could not be revealed"),
            message: error?.message ?? localizeTerm(this, "merchelloGiftCards_unknownError", "Unknown error"),
          },
        });
        return;
      }
      // Somebody may have opened another card in the meantime.
      if (this._selectedCard?.id === cardId) {
        this._selectedCard = { ...this._selectedCard, code: data.code };
      }
    } finally {
      this._isBusy = false;
    }
  }

  private async _handleLifecycle(action: "activate" | "suspend" | "cancel"): Promise<void> {
    if (this._isBusy || !this._selectedCard) return;
    const cardId = this._selectedCard.id;
    const maskedCode = this._selectedCard.maskedCode;
    if ((action === "suspend" || action === "cancel") && this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline:
            action === "suspend"
              ? localizeTerm(this, "merchelloGiftCards_suspendHeadline", "Suspend Gift Card")
              : localizeTerm(this, "merchelloGiftCards_cancelHeadline", "Cancel Gift Card"),
          content:
            action === "suspend"
              ? localizeTerm(
                  this,
                  "merchelloGiftCards_suspendConfirm",
                  "Suspend gift card %0%? It cannot be redeemed while suspended.",
                  maskedCode,
                )
              : localizeTerm(
                  this,
                  "merchelloGiftCards_cancelConfirm",
                  "Permanently cancel gift card %0%? Any remaining balance will no longer be redeemable.",
                  maskedCode,
                ),
          confirmLabel:
            action === "suspend"
              ? localizeTerm(this, "merchelloGiftCards_suspend", "Suspend")
              : localizeTerm(this, "merchelloGiftCards_cancelCard", "Cancel Card"),
          color: "danger",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        return;
      }
    }

    if (this._isBusy || !this.isConnected) return;
    this._isBusy = true;
    try {
      const res =
        action === "activate"
          ? await MerchelloApi.activateGiftCard(cardId)
          : action === "suspend"
            ? await MerchelloApi.suspendGiftCard(
                cardId,
                localizeTerm(this, "merchelloGiftCards_suspendedInBackoffice", "Suspended in Backoffice"),
              )
            : await MerchelloApi.cancelGiftCard(
                cardId,
                localizeTerm(this, "merchelloGiftCards_cancelledInBackoffice", "Cancelled in Backoffice"),
              );
      if (!this.isConnected) return;
      if (res.error || !res.data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloCommon_actionFailed", "Action failed"),
            message: res.error?.message ?? localizeTerm(this, "merchelloGiftCards_unknownError", "Unknown error"),
          },
        });
        return;
      }
      this._selectedCard = res.data;
      const successHeadline =
        action === "activate"
          ? localizeTerm(this, "merchelloGiftCards_activatedHeadline", "Gift card activated")
          : action === "suspend"
            ? localizeTerm(this, "merchelloGiftCards_suspendedHeadline", "Gift card suspended")
            : localizeTerm(this, "merchelloGiftCards_cancelledHeadline", "Gift card cancelled");
      this.#notificationContext?.peek("positive", {
        data: {
          headline: successHeadline,
          message: localizeTerm(this, "merchelloGiftCards_statusUpdatedMessage", "Gift card status updated."),
        },
      });
      await this._loadGiftCards();
    } finally {
      this._isBusy = false;
    }
  }

  private async _handleCopyBulkCsv(): Promise<void> {
    const cards = this._bulkGeneratedResult?.giftCards ?? [];
    const rows = ["Code,PIN,InitialBalance,Currency"];
    for (const gc of cards) {
      rows.push(
        [
          escapeCsvCell(gc.code),
          escapeCsvCell(gc.generatedPin ?? ""),
          escapeCsvCell(gc.initialBalance),
          escapeCsvCell(gc.currencyCode),
        ].join(","),
      );
    }
    if (typeof navigator === "undefined" || !navigator.clipboard) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloGiftCards_copyCsvFailed",
            "Clipboard access is unavailable in this browser context.",
          ),
        },
      });
      return;
    }
    try {
      await navigator.clipboard.writeText(rows.join("\n"));
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(
            this,
            "merchelloGiftCards_csvCopiedMessage",
            "Batch codes copied to clipboard as CSV.",
          ),
        },
      });
    } catch {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloGiftCards_copyCsvFailed",
            "Clipboard access is unavailable in this browser context.",
          ),
        },
      });
    }
  }

  private _isRowInteractiveTarget(e: Event): boolean {
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON", "INPUT", "UUI-CHECKBOX"]);
    return e.composedPath().some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowKeydown(e: KeyboardEvent, id: string): void {
    if (e.key !== "Enter" && e.key !== " ") return;
    if (this._isRowInteractiveTarget(e)) return;
    e.preventDefault();
    void this._selectCard(id);
  }

  private _getStatusFilterOptions(): SelectOption[] {
    return [
      { name: localizeTerm(this, "merchelloGiftCards_allStatuses", "All statuses"), value: "", selected: this._statusFilter === "" },
      { name: localizeTerm(this, "merchelloStatus_active", "Active"), value: "10", selected: this._statusFilter === "10" },
      { name: localizeTerm(this, "merchelloStatus_inactive", "Inactive"), value: "0", selected: this._statusFilter === "0" },
      { name: localizeTerm(this, "merchelloStatus_depleted", "Depleted"), value: "20", selected: this._statusFilter === "20" },
      { name: localizeTerm(this, "merchelloStatus_expired", "Expired"), value: "30", selected: this._statusFilter === "30" },
      { name: localizeTerm(this, "merchelloStatus_suspended", "Suspended"), value: "40", selected: this._statusFilter === "40" },
      { name: localizeTerm(this, "merchelloStatus_cancelled", "Cancelled"), value: "50", selected: this._statusFilter === "50" },
    ];
  }

  private _getCardTypeFilterOptions(): SelectOption[] {
    return [
      { name: localizeTerm(this, "merchelloGiftCards_allTypes", "All types"), value: "", selected: this._cardTypeFilter === "" },
      { name: localizeTerm(this, "merchelloGiftCards_typeDigital", "Gift Card (Digital)"), value: "1", selected: this._cardTypeFilter === "1" },
      { name: localizeTerm(this, "merchelloGiftCards_typePhysical", "Gift Card (Physical)"), value: "2", selected: this._cardTypeFilter === "2" },
      { name: localizeTerm(this, "merchelloGiftCards_typeStoreCredit", "Store Credit"), value: "3", selected: this._cardTypeFilter === "3" },
    ];
  }

  private _getIssueCardTypeOptions(): SelectOption[] {
    return [
      { name: localizeTerm(this, "merchelloGiftCards_typeDigital", "Gift Card (Digital)"), value: "1", selected: this._issueCardType === "1" },
      { name: localizeTerm(this, "merchelloGiftCards_typePhysical", "Gift Card (Physical)"), value: "2", selected: this._issueCardType === "2" },
      { name: localizeTerm(this, "merchelloGiftCards_typeStoreCredit", "Store Credit"), value: "3", selected: this._issueCardType === "3" },
    ];
  }

  private _clearAllFilters(): void {
    this._search = "";
    this._statusFilter = "";
    this._cardTypeFilter = "";
    this._customerIdFilter = "";
    this._page = 1;
    void this._loadGiftCards();
  }

  private _hasActiveFilters(): boolean {
    return Boolean(this._search.trim() || this._statusFilter || this._cardTypeFilter || this._customerIdFilter);
  }

  override render() {
    const hasFilters = this._hasActiveFilters();
    return html`
      <umb-body-layout header-transparent>
        <div class="toolbar">
          <div class="filters">
            <uui-input
              type="search"
              label=${localizeTerm(this, "merchelloGiftCards_searchLabel", "Search gift cards")}
              placeholder=${localizeTerm(this, "merchelloGiftCards_searchPlaceholder", "Search code, recipient, or batch...")}
              .value=${this._search}
              @input=${(e: Event) => {
                this._search = (e.target as HTMLInputElement).value;
                this._scheduleSearch();
              }}
            ></uui-input>
            <uui-select
              label=${localizeTerm(this, "merchelloGiftCards_filterByType", "Filter by type")}
              .options=${this._getCardTypeFilterOptions()}
              @change=${(e: Event) => {
                this._cardTypeFilter = (e.target as HTMLSelectElement).value as "" | "1" | "2" | "3";
                this._page = 1;
                void this._loadGiftCards();
              }}
            ></uui-select>
            <uui-select
              label=${localizeTerm(this, "merchelloGiftCards_filterByStatus", "Filter by status")}
              .options=${this._getStatusFilterOptions()}
              @change=${(e: Event) => {
                this._statusFilter = (e.target as HTMLSelectElement).value;
                this._page = 1;
                void this._loadGiftCards();
              }}
            ></uui-select>
          </div>
          <div class="actions">
            <merchello-bulk-actions-slot
              target="gift-cards"
              .storeId=${getActiveStoreId()}
              .selectedIds=${this._selectedIds}
              @merchello-bulk-action=${() => {
                this._selectedIds = [];
                void this._loadGiftCards();
              }}
            ></merchello-bulk-actions-slot>
            ${this._canManage
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloGiftCards_bulkGenerate", "Bulk Generate")}
                    @click=${() => {
                      this._showBulkForm = !this._showBulkForm;
                      this._showIssueForm = false;
                    }}
                  ></uui-button>
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloGiftCards_issueCardOrCredit", "Issue Card / Store Credit")}
                    @click=${() => {
                      this._showIssueForm = !this._showIssueForm;
                      this._showBulkForm = false;
                    }}
                  ></uui-button>
                `
              : nothing}
          </div>
        </div>

        ${this._customerIdFilter
          ? html`
              <div class="customer-filter-banner" role="status">
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloGiftCards_filteredByCustomerBanner",
                    "Showing gift cards and store credit for this customer.",
                  )}
                </span>
                <a class="inline-link" href=${getCustomerDetailHref(this._customerIdFilter)}>
                  ${localizeTerm(this, "merchelloGiftCards_viewCustomerProfile", "View customer profile")}
                </a>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                  @click=${() => {
                    this._customerIdFilter = "";
                    this._page = 1;
                    void this._loadGiftCards();
                  }}
                >
                  ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._errorMessage
          ? html`
              <div class="error-banner" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._errorMessage}</span>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  @click=${() => void this._loadGiftCards()}
                >
                  ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._showIssueForm ? this._renderIssueForm() : nothing}
        ${this._showBulkForm ? this._renderBulkForm() : nothing}
        ${this._bulkGeneratedResult
          ? html`
              <uui-box
                headline=${localizeTerm(
                  this,
                  "merchelloGiftCards_generatedBatchHeadline",
                  "Generated Batch: %0% (One-Time Codes & PINs)",
                  this._bulkGeneratedResult.batchNumber,
                )}
              >
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloGiftCards_generatedBatchWarning",
                    "Save or copy these codes and one-time PINs now — PINs are hashed and cannot be displayed again.",
                  )}
                </p>
                <div class="table-container">
                  <uui-table>
                    <uui-table-head>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_code", "Code")}</uui-table-head-cell>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloGiftCards_oneTimePin", "One-Time PIN")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloGiftCards_initialBalance", "Initial Balance")}</uui-table-head-cell>
                    </uui-table-head>
                    ${this._bulkGeneratedResult.giftCards.map(
                      (gc) => html`
                        <uui-table-row>
                          <uui-table-cell class="nowrap-col"><code>${gc.code ?? gc.maskedCode}</code></uui-table-cell>
                          <uui-table-cell class="nowrap-col">${gc.generatedPin ? html`<code>${gc.generatedPin}</code>` : "—"}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatCurrency(gc.initialBalance, gc.currencyCode)}</uui-table-cell>
                        </uui-table-row>
                      `,
                    )}
                  </uui-table>
                </div>
                <div style="margin-top: var(--uui-size-space-3); display: flex; gap: var(--uui-size-space-2);">
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloGiftCards_copyCsv", "Copy CSV")}
                    @click=${() => void this._handleCopyBulkCsv()}
                  ></uui-button>
                  <uui-button
                    look="outline"
                    label=${localizeTerm(this, "merchelloGiftCards_dismiss", "Dismiss")}
                    @click=${() => (this._bulkGeneratedResult = null)}
                  ></uui-button>
                </div>
              </uui-box>
            `
          : nothing}

        <div class="layout ${this._selectedCard ? "has-detail" : ""}">
          <uui-box headline=${localizeTerm(this, "merchelloGiftCards_issuedGiftCardsAndCredit", "Gift Cards & Store Credit")}>
            ${this._isLoading
              ? html`<uui-loader-bar></uui-loader-bar>`
              : this._items.length === 0
                ? html`
                    <merchello-empty-state
                      class="empty"
                      icon="icon-gift"
                      headline=${localizeTerm(this, "merchelloGiftCards_issuedGiftCardsAndCredit", "Gift Cards & Store Credit")}
                      message=${hasFilters
                        ? localizeTerm(
                            this,
                            "merchelloGiftCards_emptyFilteredMessage",
                            "No gift cards or store credit match the current filters.",
                          )
                        : localizeTerm(
                            this,
                            "merchelloGiftCards_emptyMessage",
                            "No gift cards found. Issue your first gift card above.",
                          )}
                    >
                      ${hasFilters
                        ? html`
                            <uui-button
                              slot="actions"
                              look="secondary"
                              label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                              @click=${this._clearAllFilters}
                            >
                              ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                            </uui-button>
                          `
                        : nothing}
                    </merchello-empty-state>
                  `
                : html`
                    <div class="table-container">
                      <uui-table>
                        <uui-table-head>
                          <uui-table-head-cell style="width: 36px;"></uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_code", "Code")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                          <uui-table-head-cell class="shown-in-detail">${localizeTerm(this, "merchelloGiftCards_recipient", "Recipient")}</uui-table-head-cell>
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloGiftCards_balance", "Balance")}</uui-table-head-cell>
                          <uui-table-head-cell class="shown-in-detail">${localizeTerm(this, "merchelloCommon_created", "Created")}</uui-table-head-cell>
                        </uui-table-head>
                        ${this._items.map(
                          (item) => {
                            const normalizedType = normalizeGiftCardType(item.cardType);
                            return html`
                              <uui-table-row
                                class="clickable ${this._selectedCard?.id === item.id ? "selected-row" : ""}"
                                tabindex="0"
                                @click=${(e: Event) => {
                                  if (this._isRowInteractiveTarget(e)) return;
                                  void this._selectCard(item.id);
                                }}
                                @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, item.id)}
                              >
                                <uui-table-cell @click=${(e: Event) => e.stopPropagation()}>
                                  <uui-checkbox
                                    aria-label=${localizeTerm(this, "merchelloGiftCards_selectCard", "Select %0%", item.maskedCode)}
                                    .checked=${live(this._selectedIds.includes(item.id))}
                                    @change=${(e: Event) =>
                                      this._toggleSelectedId(item.id, (e.target as HTMLInputElement).checked)}
                                  ></uui-checkbox>
                                </uui-table-cell>
                                <uui-table-cell class="nowrap-col"><code>${item.maskedCode}</code></uui-table-cell>
                                <uui-table-cell class="nowrap-col">
                                  <span class="badge ${normalizedType === "StoreCredit" ? "badge-info" : "badge-default"}">
                                    ${localizeGiftCardType(this, item.cardType)}
                                  </span>
                                </uui-table-cell>
                                <uui-table-cell class="nowrap-col">
                                  <merchello-status-badge
                                    .cssClass=${item.statusCssClass || "badge-default"}
                                    .label=${item.statusLabel || normalizeGiftCardStatus(item.status)}
                                  ></merchello-status-badge>
                                </uui-table-cell>
                                <uui-table-cell class="shown-in-detail">${item.recipientEmail || item.recipientName || "—"}</uui-table-cell>
                                <uui-table-cell class="numeric-col">
                                  <strong>${formatCurrency(item.currentBalance, item.currencyCode)}</strong>
                                  / ${formatCurrency(item.initialBalance, item.currencyCode)}
                                </uui-table-cell>
                                <uui-table-cell class="nowrap-col shown-in-detail">${formatShortDate(item.dateCreated)}</uui-table-cell>
                              </uui-table-row>
                            `;
                          },
                        )}
                      </uui-table>
                    </div>
                    <merchello-pagination
                      .state=${{
                        page: this._page,
                        pageSize: this._pageSize,
                        totalItems: this._totalItems,
                        totalPages: this._totalPages,
                      }}
                      ?disabled=${this._isLoading || this._isBusy}
                      @page-change=${this._handlePageChange}
                    ></merchello-pagination>
                  `}
          </uui-box>

          ${this._selectedCard ? this._renderDetailPanel(this._selectedCard) : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  private _renderIssueForm() {
    const isStoreCredit = this._issueCardType === "3";
    return html`
      <uui-box
        headline=${isStoreCredit
          ? localizeTerm(this, "merchelloGiftCards_issueStoreCreditHeadline", "Issue Store Credit")
          : localizeTerm(this, "merchelloGiftCards_issueNewHeadline", "Issue New Gift Card")}
        class="form-box"
      >
        <div class="grid">
          <label>
            ${localizeTerm(this, "merchelloCommon_type", "Type")}
            <uui-select
              label=${localizeTerm(this, "merchelloGiftCards_cardTypeLabel", "Card type")}
              .options=${this._getIssueCardTypeOptions()}
              @change=${(e: Event) => {
                this._issueCardType = (e.target as HTMLSelectElement).value as "1" | "2" | "3";
                if (this._issueCardType === "3") {
                  this._issueGeneratePin = false;
                }
              }}
            ></uui-select>
          </label>
          <label>
            ${localizeTerm(this, "merchelloGiftCards_initialBalance", "Initial Balance")}
            <uui-input
              label=${localizeTerm(this, "merchelloGiftCards_initialBalance", "Initial Balance")}
              type="number"
              step="0.01"
              .value=${this._issueBalance}
              @input=${(e: Event) => (this._issueBalance = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <div class="customer-picker-field">
            <span class="field-label">
              ${isStoreCredit
                ? localizeTerm(this, "merchelloGiftCards_customerRequiredLabel", "Customer (recommended for Store Credit)")
                : localizeTerm(this, "merchelloGiftCards_customerOptionalLabel", "Customer (optional)")}
            </span>
            <div class="picker-row">
              <span class="picker-value">
                ${this._issueCustomerId
                  ? this._issueCustomerLabel
                  : localizeTerm(this, "merchelloGiftCards_noCustomerSelected", "No customer selected")}
              </span>
              <uui-button
                compact
                look="secondary"
                label=${this._issueCustomerId
                  ? localizeTerm(this, "merchelloGiftCards_changeCustomer", "Change customer")
                  : localizeTerm(this, "merchelloGiftCards_selectCustomer", "Select customer")}
                @click=${() => void this._openIssueCustomerPicker()}
              >
                ${this._issueCustomerId
                  ? localizeTerm(this, "merchelloGiftCards_changeCustomer", "Change customer")
                  : localizeTerm(this, "merchelloGiftCards_selectCustomer", "Select customer")}
              </uui-button>
              ${this._issueCustomerId
                ? html`
                    <uui-button
                      compact
                      look="outline"
                      color="danger"
                      label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      @click=${this._clearIssueCustomer}
                    >
                      ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                    </uui-button>
                  `
                : nothing}
            </div>
          </div>
          <label>
            ${localizeTerm(this, "merchelloGiftCards_recipientEmail", "Recipient Email")}
            <uui-input
              label=${localizeTerm(this, "merchelloGiftCards_recipientEmail", "Recipient Email")}
              type="email"
              placeholder=${localizeTerm(this, "merchelloGiftCards_recipientEmailPlaceholder", "recipient@example.com")}
              .value=${this._issueEmail}
              @input=${(e: Event) => (this._issueEmail = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            ${localizeTerm(this, "merchelloGiftCards_recipientName", "Recipient Name")}
            <uui-input
              label=${localizeTerm(this, "merchelloGiftCards_recipientName", "Recipient Name")}
              placeholder=${localizeTerm(this, "merchelloGiftCards_recipientNamePlaceholder", "Jane Doe")}
              .value=${this._issueName}
              @input=${(e: Event) => (this._issueName = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            ${localizeTerm(this, "merchelloGiftCards_personalMessage", "Personal Message")}
            <uui-input
              label=${localizeTerm(this, "merchelloGiftCards_personalMessage", "Personal Message")}
              placeholder=${localizeTerm(this, "merchelloGiftCards_personalMessagePlaceholder", "Happy Birthday!")}
              .value=${this._issueMessage}
              @input=${(e: Event) => (this._issueMessage = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
        </div>
        <div class="checkbox-row">
          <uui-checkbox
            label=${localizeTerm(this, "merchelloGiftCards_activateImmediately", "Activate immediately")}
            .checked=${this._issueActivateNow}
            @change=${(e: Event) => (this._issueActivateNow = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
          <uui-checkbox
            label=${localizeTerm(this, "merchelloGiftCards_canBeReloaded", "Can be reloaded")}
            .checked=${this._issueReloadable}
            @change=${(e: Event) => (this._issueReloadable = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
          ${!isStoreCredit
            ? html`
                <uui-checkbox
                  label=${localizeTerm(this, "merchelloGiftCards_generateSecurityPin", "Generate security PIN")}
                  .checked=${this._issueGeneratePin}
                  @change=${(e: Event) => (this._issueGeneratePin = (e.target as HTMLInputElement).checked)}
                ></uui-checkbox>
              `
            : nothing}
        </div>
        <div class="form-actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => (this._showIssueForm = false)}
          ></uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${isStoreCredit
              ? localizeTerm(this, "merchelloGiftCards_issueStoreCreditAction", "Issue Store Credit")
              : localizeTerm(this, "merchelloGiftCards_createGiftCard", "Create Gift Card")}
            ?disabled=${this._isBusy}
            @click=${() => void this._handleIssueCard()}
          ></uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderBulkForm() {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloGiftCards_bulkGenerateHeadline", "Bulk Generate Gift Cards")} class="form-box">
        <div class="grid">
          <label>
            ${localizeTerm(this, "merchelloGiftCards_bulkQuantity", "Quantity (1–500)")}
            <uui-input
              label=${localizeTerm(this, "merchelloGiftCards_bulkQuantity", "Quantity (1–500)")}
              type="number"
              min="1"
              max="500"
              .value=${this._bulkCount}
              @input=${(e: Event) => (this._bulkCount = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            ${localizeTerm(this, "merchelloGiftCards_balanceEach", "Balance Each")}
            <uui-input
              label=${localizeTerm(this, "merchelloGiftCards_balanceEach", "Balance Each")}
              type="number"
              step="0.01"
              .value=${this._bulkBalance}
              @input=${(e: Event) => (this._bulkBalance = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            ${localizeTerm(this, "merchelloGiftCards_batchLabel", "Batch Label")}
            <uui-input
              label=${localizeTerm(this, "merchelloGiftCards_batchLabel", "Batch Label")}
              placeholder=${localizeTerm(this, "merchelloGiftCards_batchLabelPlaceholder", "HOLIDAY-2026")}
              .value=${this._bulkBatch}
              @input=${(e: Event) => (this._bulkBatch = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
        </div>
        <div class="checkbox-row">
          <uui-checkbox
            label=${localizeTerm(this, "merchelloGiftCards_generatePinsForEach", "Generate security PINs for each card")}
            .checked=${this._bulkGeneratePin}
            @change=${(e: Event) => (this._bulkGeneratePin = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
          <uui-checkbox
            label=${localizeTerm(this, "merchelloGiftCards_canBeReloaded", "Can be reloaded")}
            .checked=${this._bulkReloadable}
            @change=${(e: Event) => (this._bulkReloadable = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
        </div>
        <div class="form-actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => (this._showBulkForm = false)}
          ></uui-button>
          <uui-button
            look="primary"
            label=${localizeTerm(this, "merchelloGiftCards_generateBatch", "Generate Batch")}
            ?disabled=${this._isBusy}
            @click=${() => void this._handleBulkGenerate()}
          ></uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderCode(card: GiftCardDetailDto) {
    if (card.code) {
      return html`
        <div>
          <strong>${localizeTerm(this, "merchelloGiftCards_fullCode", "Full Code")}:</strong> <code>${card.code}</code>
          ${this._canViewCodes
            ? nothing
            : html`<br /><small>${localizeTerm(this, "merchelloGiftCards_copyCodeNow", "Copy the code now. It is shown only once.")}</small>`}
        </div>
      `;
    }

    const hint = localizeTerm(this, "merchelloGiftCards_revealCodeHint", "Every reveal is recorded in the audit trail.");
    return html`
      <div class="meta-badge-row">
        <strong>${localizeTerm(this, "merchelloCommon_code", "Code")}:</strong> <code>${card.maskedCode}</code>
        ${this._canViewCodes
          ? html`<uui-button
              compact
              look="outline"
              title=${hint}
              label=${localizeTerm(this, "merchelloGiftCards_revealCode", "Reveal code")}
              ?disabled=${this._isBusy}
              @click=${() => void this._handleRevealCode()}
            ></uui-button>`
          : nothing}
      </div>
    `;
  }

  private _renderDetailPanel(card: GiftCardDetailDto) {
    const statusName = normalizeGiftCardStatus(card.status);
    const cardTypeName = normalizeGiftCardType(card.cardType);
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloGiftCards_detailHeadline", "Gift Card %0%", card.maskedCode)}>
        <div slot="header-actions">
          <uui-button
            compact
            look="outline"
            label=${localizeTerm(this, "merchelloCommon_close", "Close")}
            @click=${() => {
              this._selectedCard = null;
              this._oneTimePin = null;
            }}
          >
            ${localizeTerm(this, "merchelloCommon_close", "Close")}
          </uui-button>
        </div>
        ${this._oneTimePin
          ? html`
              <div class="pin-banner" role="status">
                <strong>${localizeTerm(this, "merchelloGiftCards_oneTimeSecurityPin", "One-Time Security PIN")}:</strong> <code>${this._oneTimePin}</code>
                <small>${localizeTerm(this, "merchelloGiftCards_pinWarning", "Record this PIN now — it is hashed and cannot be viewed again.")}</small>
              </div>
            `
          : nothing}
        <div class="detail-meta">
          ${this._renderCode(card)}
          <div class="meta-badge-row">
            <strong>${localizeTerm(this, "merchelloCommon_type", "Type")}:</strong>
            <span class="badge ${cardTypeName === "StoreCredit" ? "badge-info" : "badge-default"}">
              ${localizeGiftCardType(this, card.cardType)}
            </span>
          </div>
          <div class="meta-badge-row">
            <strong>${localizeTerm(this, "merchelloCommon_status", "Status")}:</strong>
            <merchello-status-badge
              .cssClass=${card.statusCssClass || "badge-default"}
              .label=${card.statusLabel || statusName}
            ></merchello-status-badge>
          </div>
          <div>
            <strong>${localizeTerm(this, "merchelloGiftCards_currentBalance", "Current Balance")}:</strong>
            ${formatCurrency(card.currentBalance, card.currencyCode)}
            ${localizeTerm(
              this,
              "merchelloGiftCards_initialBalanceParen",
              "(Initial: %0%)",
              formatCurrency(card.initialBalance, card.currencyCode),
            )}
          </div>
          ${card.issuedToCustomerId
            ? html`
                <div>
                  <strong>${localizeTerm(this, "merchelloGiftCards_issuedToCustomer", "Customer")}:</strong>
                  <a class="inline-link" href=${getCustomerDetailHref(card.issuedToCustomerId)}>
                    ${card.recipientName || card.recipientEmail || localizeTerm(this, "merchelloGiftCards_viewCustomerProfile", "View customer profile")}
                  </a>
                </div>
              `
            : nothing}
          ${card.recipientEmail || card.recipientName
            ? html`
                <div>
                  <strong>${localizeTerm(this, "merchelloGiftCards_recipient", "Recipient")}:</strong>
                  ${[card.recipientName, card.recipientEmail ? `(${card.recipientEmail})` : ""].filter(Boolean).join(" ")}
                </div>
              `
            : nothing}
          ${card.sourceInvoiceId
            ? html`
                <div>
                  <strong>${localizeTerm(this, "merchelloGiftCards_sourceOrder", "Source Order")}:</strong>
                  <a class="inline-link" href=${getOrderDetailHref(card.sourceInvoiceId)}>
                    ${localizeTerm(this, "merchelloGiftCards_viewOrder", "View order")}
                  </a>
                </div>
              `
            : nothing}
          ${card.expirationDate
            ? html`<div><strong>${localizeTerm(this, "merchelloCommon_expires", "Expires")}:</strong> ${formatCalendarDay(card.expirationDate)}</div>`
            : nothing}
        </div>

        ${this._canManage
          ? html`
              <div class="detail-actions">
                ${statusName === "Inactive" || statusName === "Suspended"
                  ? html`<uui-button look="primary" color="positive" label=${localizeTerm(this, "merchelloCommon_activate", "Activate")} ?disabled=${this._isBusy} @click=${() => void this._handleLifecycle("activate")}></uui-button>`
                  : nothing}
                ${statusName === "Active"
                  ? html`<uui-button look="secondary" label=${localizeTerm(this, "merchelloGiftCards_suspend", "Suspend")} ?disabled=${this._isBusy} @click=${() => void this._handleLifecycle("suspend")}></uui-button>`
                  : nothing}
                ${statusName !== "Cancelled"
                  ? html`<uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloGiftCards_cancelCard", "Cancel Card")} ?disabled=${this._isBusy} @click=${() => void this._handleLifecycle("cancel")}></uui-button>`
                  : nothing}
              </div>

              <div class="mini-form">
                <h4>
                  ${card.isReloadable
                    ? localizeTerm(this, "merchelloGiftCards_reloadAdjustHeading", "Reload / Adjust Balance")
                    : localizeTerm(this, "merchelloGiftCards_adjustHeading", "Adjust Balance")}
                </h4>
                ${card.isReloadable
                  ? html`
                      <div class="row reload-row">
                        <uui-input type="number" step="0.01" label=${localizeTerm(this, "merchelloGiftCards_reloadAmount", "Reload amount")} .value=${this._reloadAmount} @input=${(e: Event) => (this._reloadAmount = (e.target as HTMLInputElement).value)}></uui-input>
                        <uui-button look="secondary" label=${localizeTerm(this, "merchelloGiftCards_reload", "Reload")} ?disabled=${this._isBusy} @click=${() => void this._handleReload()}></uui-button>
                      </div>
                    `
                  : html`<small class="not-reloadable">${localizeTerm(this, "merchelloGiftCards_notReloadableHint", "This card was issued without the option to reload it.")}</small>`}
                <div class="row">
                  <uui-input type="number" step="0.01" label=${localizeTerm(this, "merchelloGiftCards_adjustAmountPlaceholder", "+/- delta amount")} placeholder=${localizeTerm(this, "merchelloGiftCards_adjustAmountPlaceholder", "+/- delta amount")} .value=${this._adjustAmount} @input=${(e: Event) => (this._adjustAmount = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-input label=${localizeTerm(this, "merchelloGiftCards_adjustReasonPlaceholder", "Adjustment reason")} placeholder=${localizeTerm(this, "merchelloGiftCards_adjustReasonPlaceholder", "Adjustment reason")} .value=${this._adjustReason} @input=${(e: Event) => (this._adjustReason = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-button look="secondary" label=${localizeTerm(this, "merchelloGiftCards_adjust", "Adjust")} ?disabled=${this._isBusy} @click=${() => void this._handleAdjust()}></uui-button>
                </div>
              </div>
            `
          : nothing}

        <h4>${localizeTerm(this, "merchelloGiftCards_transactionLedger", "Transaction Ledger")}</h4>
        ${card.transactions.length === 0
          ? html`<p class="empty-ledger">${localizeTerm(this, "merchelloGiftCards_noTransactions", "No transactions yet.")}</p>`
          : html`
              <ul class="ledger">
                ${card.transactions.map(
                  (tx) => html`
                    <li>
                      <span>
                        <strong>${localizeGiftCardTransactionType(this, tx.transactionType, tx.transactionTypeLabel)}</strong>
                        (${formatCurrency(tx.amount, card.currencyCode)}) — ${localizeTerm(this, "merchelloGiftCards_ledgerBalance", "Balance: %0%", formatCurrency(tx.balanceAfter, card.currencyCode))}
                      </span>
                      <div class="ledger-meta">
                        <small>${[tx.description, formatDateTime(tx.dateCreated)].filter(Boolean).join(" • ")}</small>
                        ${tx.invoiceId || tx.returnId
                          ? html`
                              <span class="ledger-links">
                                ${tx.invoiceId
                                  ? html`<a class="inline-link" href=${getOrderDetailHref(tx.invoiceId)}>${localizeTerm(this, "merchelloGiftCards_viewOrder", "View order")}</a>`
                                  : nothing}
                                ${tx.returnId
                                  ? html`<a class="inline-link" href=${getReturnDetailHref(tx.returnId)}>${localizeTerm(this, "merchelloGiftCards_viewReturn", "View return")}</a>`
                                  : nothing}
                              </span>
                            `
                          : nothing}
                      </div>
                    </li>
                  `,
                )}
              </ul>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    badgeStyles,
    css`
      :host { display: block; height: 100%; }
      .toolbar { display: flex; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 16px; flex-wrap: wrap; }
      .filters { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
      .actions, .form-actions, .detail-actions { display: flex; gap: 8px; flex-wrap: wrap; margin-top: 12px; align-items: center; }
      .form-box { margin-bottom: 16px; }
      .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 12px; }
      .grid label, .customer-picker-field { display: flex; flex-direction: column; gap: 4px; font-size: var(--uui-type-small-size); font-weight: 600; }
      .picker-row { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; font-weight: 400; min-height: 36px; }
      .picker-value { color: var(--uui-color-text-alt); font-size: var(--uui-type-small-size); }
      .checkbox-row { display: flex; gap: 16px; margin-top: 12px; flex-wrap: wrap; }
      .layout { display: grid; grid-template-columns: minmax(0, 1fr); gap: 16px; }
      @media (min-width: 1100px) { .layout.has-detail { grid-template-columns: minmax(0, 1.4fr) minmax(360px, 1fr); align-items: start; } }
      @media (min-width: 1100px) { .layout.has-detail .shown-in-detail { display: none; } }
      uui-table-row.selected-row { background: color-mix(in srgb, var(--uui-color-selected, #3544b1) 8%, transparent); }
      .clickable { cursor: pointer; }
      .clickable:focus-visible { outline: 2px solid var(--uui-color-interactive); outline-offset: -2px; }
      .pin-banner { display: flex; flex-direction: column; gap: 4px; padding: 10px 12px; margin-bottom: 12px; border: 1px solid var(--uui-color-positive-standalone); border-radius: var(--uui-border-radius); background: var(--uui-color-surface-alt); }
      .customer-filter-banner, .error-banner { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; padding: 10px 14px; margin-bottom: 14px; border-radius: var(--uui-border-radius); font-size: var(--uui-type-small-size); }
      .customer-filter-banner { background: var(--uui-color-surface); border: 1px solid var(--uui-color-border); border-inline-start: 4px solid var(--uui-color-interactive); }
      .error-banner { background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface)); border-inline-start: 4px solid var(--uui-color-danger); color: var(--uui-color-danger); }
      .inline-link { color: var(--uui-color-interactive); font-weight: 600; text-decoration: none; }
      .inline-link:hover { text-decoration: underline; }
      .detail-meta { display: flex; flex-direction: column; gap: 8px; font-size: var(--uui-type-default-size); }
      .meta-badge-row { display: flex; align-items: center; gap: 8px; }
      .mini-form { margin-top: 16px; padding-top: 12px; border-top: 1px solid var(--uui-color-border); }
      .row { display: flex; gap: 8px; margin-bottom: 8px; align-items: center; }
      .ledger { list-style: none; padding: 0; margin: 0; display: flex; flex-direction: column; gap: 8px; }
      .ledger li { display: flex; flex-direction: column; gap: 4px; padding: 8px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); }
      .ledger-meta { display: flex; justify-content: space-between; align-items: center; gap: 8px; flex-wrap: wrap; }
      .ledger-links { display: inline-flex; gap: 10px; font-size: var(--uui-type-small-size); }
      .empty-ledger { color: var(--uui-color-text-alt); }
    `,
  ];
}

export default MerchelloGiftCardsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-gift-cards-list": MerchelloGiftCardsListElement;
  }
}
