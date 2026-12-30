import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbRoute, UmbRouterSlotInitEvent, UmbRouterSlotChangeEvent } from "@umbraco-cms/backoffice/router";
import type {
  CustomerAddressDto,
  CustomerDetailDto,
  CustomerSavedPaymentMethodDto,
  UpdateCustomerDto,
} from "@customers/types/customer.types.js";
import type { MerchelloCustomersWorkspaceContext } from "@customers/contexts/customers-workspace.context.js";
import type { ConfiguredLanguageDto } from "@localization/types/localization.types.js";
import type { OrderListItemDto } from "@orders/types/order.types.js";
import { COMPACT_ORDER_COLUMNS } from "@orders/types/order.types.js";
import type { OrderClickEventDetail } from "@orders/components/order-table.element.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import type { SelectOption } from "@shared/types/index.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode } from "@api/store-settings.js";
import {
  formatCurrency,
  formatCalendarDay,
  formatDateTime,
  formatNumber,
  formatShortDate,
  getCurrencyStep,
} from "@shared/utils/formatting.js";
import {
  getCustomersListHref,
  getDraftOrdersListHref,
  getGiftCardsListHref,
  getOrderDetailHref,
  getReturnDetailHref,
  getSegmentDetailHref,
  getSubscriptionsListHref,
  navigateToCustomersList,
  navigateToOrderDetail,
  navigateToOutstandingList,
} from "@shared/utils/navigation.js";
import { MERCHELLO_CUSTOMER_ADDRESS_MODAL } from "@customers/modals/customer-address-modal.token.js";
import { MERCHELLO_CUSTOMER_DSAR_MODAL } from "@customers/modals/customer-dsar-modal.token.js";
import { MERCHELLO_CUSTOMER_ERASE_MODAL } from "@customers/modals/customer-erase-modal.token.js";
import { MERCHELLO_CUSTOMER_MERGE_MODAL } from "@customers/modals/customer-merge-modal.token.js";
import { MERCHELLO_GENERATE_STATEMENT_MODAL } from "@orders/modals/generate-statement-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import {
  formatMarketingConsentSource,
  getMarketingStatusMeta,
  isPendingMarketingConfirmation,
} from "@customers/utils/marketing-consent.utils.js";
import { getCustomerDeleteWarnings, showCustomerDeleteWarnings } from "@customers/utils/customer-delete.utils.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { tabBadgeStyles } from "@shared/styles/tab-badge.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import "@umbraco-cms/backoffice/member";
import "@shared/components/tag-input.element.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/merchello-status-badge.element.js";
import "@orders/components/order-table.element.js";

function stubComponent(): HTMLElement {
  return document.createElement("div");
}

@customElement("merchello-customer-detail")
export class MerchelloCustomerDetailElement extends UmbElementMixin(LitElement) {
  @state() private _customer: CustomerDetailDto | undefined;
  @state() private _isLoading = false;
  @state() private _loadError: string | undefined;
  @state() private _activePath = "tab/overview";
  @state() private _routerPath = "";

  // Editable form state
  @state() private _email = "";
  @state() private _firstName = "";
  @state() private _lastName = "";
  @state() private _phone = "";
  @state() private _notes = "";
  @state() private _preferredCulture = "";
  @state() private _originalPreferredCulture = "";
  @state() private _memberKey = "";
  @state() private _originalMemberKey = "";
  @state() private _tags: string[] = [];
  @state() private _allTags: string[] = [];
  @state() private _isFlagged = false;
  @state() private _acceptsMarketing = false;
  @state() private _originalAcceptsMarketing = false;
  @state() private _taxExempt = false;
  @state() private _taxExemptionNumber = "";
  @state() private _originalTaxExemptionNumber = "";
  @state() private _hasAccountTerms = false;
  @state() private _paymentTermsDays = "";
  @state() private _originalPaymentTermsDays = "";
  @state() private _creditLimit = "";
  @state() private _originalCreditLimit = "";
  @state() private _configuredLanguages: ConfiguredLanguageDto[] = [];
  @state() private _fieldErrors: Record<string, string> = {};
  @state() private _isSaving = false;
  @state() private _isDeleting = false;
  @state() private _isResendingConfirmation = false;
  @state() private _isSendingAccountActivation = false;
  @state() private _isCancellingPendingMarketing = false;
  @state() private _revokingPaymentMethodId: string | null = null;

  // Paginated orders state
  @state() private _orders: OrderListItemDto[] = [];
  @state() private _isLoadingOrders = false;
  @state() private _ordersError: string | null = null;
  @state() private _ordersPage = 1;
  @state() private _ordersPageSize = 10;
  @state() private _ordersTotalItems = 0;
  @state() private _ordersTotalPages = 0;

  // Saved addresses state
  @state() private _addresses: CustomerAddressDto[] = [];
  @state() private _addressActionError: string | null = null;
  @state() private _busyAddressId: string | null = null;

  #workspaceContext?: MerchelloCustomersWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #saveShortcut?: MerchelloSaveShortcutController;
  #isConnected = false;
  #initialSnapshot = "";
  #loadedOrdersCustomerId?: string;
  #ordersRequestId = 0;

  private _routes: UmbRoute[] = [
    { path: "tab/overview", component: stubComponent },
    { path: "tab/commerce", component: stubComponent },
    { path: "tab/activity", component: stubComponent },
    { path: "", redirectTo: "tab/overview" },
    { path: "**", redirectTo: "tab/overview" },
  ];

  constructor() {
    super();

    this.#saveShortcut = new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () => !this._isSaving && !this._isReadOnly && this._isDirty(),
      isDirty: () => !this._isReadOnly && this._isDirty(),
      sameWorkspacePrefix: () =>
        this._customer?.id ? `edit/customers/customer/${this._customer.id}` : undefined,
    });

    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloCustomersWorkspaceContext;
      if (!this.#workspaceContext) return;
      this.observe(this.#workspaceContext.customer, (customer) => {
        const previousId = this._customer?.id;
        this._customer = customer;
        if (customer) {
          this._syncFormFromCustomer(customer);
          if (customer.id !== previousId || this.#loadedOrdersCustomerId !== customer.id) {
            this.#loadedOrdersCustomerId = customer.id;
            this._ordersPage = 1;
            void this._loadOrders(customer.id);
          }
        }
      }, "_customer");
      this.observe(this.#workspaceContext.isLoadingCustomer, (isLoading) => {
        this._isLoading = isLoading;
      }, "_isLoadingCustomer");
      this.observe(this.#workspaceContext.customerLoadError, (err) => {
        this._loadError = err;
      }, "_customerLoadError");
    });

    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  #handleStoreChanged = (): void => {
    if (this._customer?.id) {
      if (this._isDirty()) {
        // Keep unsaved customer edits intact; only refresh store-scoped orders list
        void this._loadOrders(this._customer.id);
        return;
      }
      void this.#workspaceContext?.reloadCustomer();
      void this._loadOrders(this._customer.id);
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadAllTags();
    void this._loadConfiguredLanguages();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite);
  }

  private get _canExport(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersExport);
  }

  private get _canErase(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersErase);
  }

  private get _isAnonymized(): boolean {
    return Boolean(this._customer?.isAnonymized);
  }

  private get _isReadOnly(): boolean {
    return this._isAnonymized || !this._canWrite;
  }

  private _syncFormFromCustomer(customer: CustomerDetailDto): void {
    this._email = customer.email ?? "";
    this._firstName = customer.firstName ?? "";
    this._lastName = customer.lastName ?? "";
    this._phone = customer.phone ?? "";
    this._notes = customer.notes ?? "";
    this._preferredCulture = customer.preferredCulture ?? "";
    this._originalPreferredCulture = this._preferredCulture;
    this._memberKey = customer.memberKey ?? "";
    this._originalMemberKey = this._memberKey;
    this._tags = [...(customer.tags ?? [])];
    this._isFlagged = Boolean(customer.isFlagged);
    this._acceptsMarketing = Boolean(customer.acceptsMarketing);
    this._originalAcceptsMarketing = this._acceptsMarketing;
    this._taxExempt = Boolean(customer.taxExempt);
    this._taxExemptionNumber = customer.taxExemptionNumber ?? "";
    this._originalTaxExemptionNumber = this._taxExemptionNumber;
    this._hasAccountTerms = Boolean(customer.hasAccountTerms);
    this._paymentTermsDays = customer.paymentTermsDays?.toString() ?? "";
    this._originalPaymentTermsDays = this._paymentTermsDays;
    this._creditLimit = customer.creditLimit?.toString() ?? "";
    this._originalCreditLimit = this._creditLimit;
    this._addresses = [...(customer.addresses ?? [])];
    this._fieldErrors = {};
    this.#initialSnapshot = this._serializeFormSnapshot();
  }

  private _serializeFormSnapshot(): string {
    return JSON.stringify({
      email: this._email,
      firstName: this._firstName,
      lastName: this._lastName,
      phone: this._phone,
      notes: this._notes,
      preferredCulture: this._preferredCulture,
      memberKey: this._memberKey,
      tags: this._tags,
      isFlagged: this._isFlagged,
      acceptsMarketing: this._acceptsMarketing,
      taxExempt: this._taxExempt,
      taxExemptionNumber: this._taxExemptionNumber,
      hasAccountTerms: this._hasAccountTerms,
      paymentTermsDays: this._paymentTermsDays,
      creditLimit: this._creditLimit,
    });
  }

  private _isDirty(): boolean {
    if (!this._customer) return false;
    return this._serializeFormSnapshot() !== this.#initialSnapshot;
  }

  private _handleDiscardChanges(): void {
    if (this._customer) {
      this._syncFormFromCustomer(this._customer);
    }
  }

  private async _loadAllTags(): Promise<void> {
    const { data } = await MerchelloApi.getAllCustomerTags();
    if (!this.#isConnected) return;
    this._allTags = data ?? [];
  }

  private async _loadConfiguredLanguages(): Promise<void> {
    if (typeof MerchelloApi.getConfiguredLanguages !== "function") return;
    const { data } = await MerchelloApi.getConfiguredLanguages();
    if (!this.#isConnected || !data) return;
    this._configuredLanguages = data.languages ?? [];
  }

  private async _loadOrders(customerId: string): Promise<void> {
    const requestId = ++this.#ordersRequestId;
    this._isLoadingOrders = true;
    this._ordersError = null;
    const { data, error } = await MerchelloApi.getCustomerOrdersById(
      customerId,
      this._ordersPage,
      this._ordersPageSize,
    );
    if (!this.#isConnected || requestId !== this.#ordersRequestId) return;
    this._isLoadingOrders = false;
    if (error) {
      this._ordersError = error.message;
      return;
    }
    this._orders = data?.items ?? [];
    this._ordersTotalItems = data?.totalItems ?? 0;
    this._ordersTotalPages = data?.totalPages ?? 0;
  }

  private _handleOrdersPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    if (!this._customer?.id) return;
    this._ordersPage = e.detail.page;
    void this._loadOrders(this._customer.id);
  }

  private _getOrdersPaginationState(): PaginationState {
    return {
      page: this._ordersPage,
      pageSize: this._ordersPageSize,
      totalItems: this._ordersTotalItems,
      totalPages: this._ordersTotalPages,
    };
  }

  private _handleOrderClick(e: CustomEvent<OrderClickEventDetail>): void {
    navigateToOrderDetail(e.detail.orderId);
  }

  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath ?? "";
  }

  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "tab/overview";
  }

  private _getDisplayName(): string {
    if (!this._customer) return localizeTerm(this, "merchelloCustomers_customer", "Customer");
    const fullName = [this._customer.firstName, this._customer.lastName].filter(Boolean).join(" ").trim();
    return fullName || this._customer.email || localizeTerm(this, "merchelloCustomers_customer", "Customer");
  }

  private _getEffectiveCurrency(): string {
    return this._customer?.currencyCode || getCurrencyCode();
  }

  private async _handleCopyEmail(): Promise<void> {
    const email = this._customer?.email;
    if (!email || !navigator.clipboard?.writeText) return;
    try {
      await navigator.clipboard.writeText(email);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(this, "merchelloCustomers_copiedEmailMessage", "Copied %0% to clipboard.", email),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_copyFailedHeadline", "Copy failed"),
          message: localizeTerm(this, "merchelloCustomers_copyEmailFailedMessage", "Unable to copy email address."),
        },
      });
    }
  }

  private _validateForm(): boolean {
    const errors: Record<string, string> = {};
    const trimmedEmail = this._email.trim();
    if (!trimmedEmail || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(trimmedEmail)) {
      errors.email = localizeTerm(this, "merchelloCustomers_validEmailRequired", "Enter a valid email address.");
    }

    if (this._hasAccountTerms && this._paymentTermsDays.trim()) {
      const terms = Number(this._paymentTermsDays.trim());
      if (!/^\d+$/.test(this._paymentTermsDays.trim()) || !Number.isFinite(terms) || terms < 1 || terms > 365) {
        errors.paymentTermsDays = localizeTerm(
          this,
          "merchelloCustomers_paymentTermsValidation",
          "Payment terms must be a whole number from 1 to 365.",
        );
      }
    }

    if (this._hasAccountTerms && this._creditLimit.trim()) {
      const limit = Number(this._creditLimit.trim());
      if (!Number.isFinite(limit) || limit < 0) {
        errors.creditLimit = localizeTerm(
          this,
          "merchelloCustomers_creditLimitValidation",
          "Credit limit must be zero or greater.",
        );
      }
    }

    this._fieldErrors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _confirmDiscardUnsavedEdits(): Promise<boolean> {
    if (!this._isDirty() || !this.#modalManager) return true;
    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloCommon_unsavedChangesHeadline", "Unsaved changes"),
        content: localizeTerm(
          this,
          "merchelloCustomers_unsavedChangesReloadConfirm",
          "You have unsaved profile edits. Continuing will discard those edits and reload the customer profile.",
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_discardChanges", "Discard changes"),
        color: "danger",
      },
    });
    try {
      await modal.onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  private async _handleRefresh(): Promise<void> {
    if (!this._customer?.id) return;
    if (!(await this._confirmDiscardUnsavedEdits())) return;
    if (!this.#isConnected) return;
    void this.#workspaceContext?.reloadCustomer();
    void this._loadOrders(this._customer.id);
  }

  private async _handleSave(): Promise<void> {
    if (!this._customer?.id || this._isReadOnly || this._isSaving) return;

    const tagInput = this.shadowRoot?.querySelector<HTMLElement & { commitPendingInput?: () => string[] }>(
      "merchello-tag-input",
    );
    if (tagInput?.commitPendingInput) {
      this._tags = tagInput.commitPendingInput();
    }

    if (!this._validateForm()) {
      if (this._routerPath && !this._activePath.includes("tab/overview")) {
        history.pushState({}, "", `${this._routerPath}/tab/overview`);
        this._activePath = "tab/overview";
      }
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_validationErrorHeadline", "Validation error"),
          message: localizeTerm(this, "merchelloCustomers_validationErrorMessage", "Please fix the errors before saving."),
        },
      });
      return;
    }

    const dto: UpdateCustomerDto = {
      email: this._email.trim(),
      firstName: this._firstName.trim(),
      lastName: this._lastName.trim(),
      phone: this._phone.trim(),
      notes: this._notes.trim(),
      tags: this._tags,
      isFlagged: this._isFlagged,
      taxExempt: this._taxExempt,
      hasAccountTerms: this._hasAccountTerms,
    };

    // Preserve PendingConfirmation unless explicitly toggled
    if (this._acceptsMarketing !== this._originalAcceptsMarketing) {
      dto.acceptsMarketing = this._acceptsMarketing;
    }

    if (this._taxExempt) {
      const trimmedExemption = this._taxExemptionNumber.trim();
      if (trimmedExemption) {
        dto.taxExemptionNumber = trimmedExemption;
      } else if (this._originalTaxExemptionNumber) {
        dto.clearTaxExemptionNumber = true;
      }
    } else if (this._originalTaxExemptionNumber) {
      dto.clearTaxExemptionNumber = true;
    }

    const trimmedCulture = this._preferredCulture.trim();
    if (trimmedCulture) {
      dto.preferredCulture = trimmedCulture;
    } else if (this._originalPreferredCulture) {
      dto.clearPreferredCulture = true;
    }

    const trimmedMember = this._memberKey.trim();
    if (trimmedMember) {
      dto.memberKey = trimmedMember;
    } else if (this._originalMemberKey) {
      dto.clearMemberKey = true;
    }

    if (this._hasAccountTerms) {
      if (this._paymentTermsDays.trim()) {
        dto.paymentTermsDays = Number(this._paymentTermsDays.trim());
      } else if (this._originalPaymentTermsDays) {
        dto.clearPaymentTermsDays = true;
      }

      if (this._creditLimit.trim()) {
        dto.creditLimit = Number(this._creditLimit.trim());
      } else if (this._originalCreditLimit) {
        dto.clearCreditLimit = true;
      }
    } else {
      if (this._originalPaymentTermsDays) dto.clearPaymentTermsDays = true;
      if (this._originalCreditLimit) dto.clearCreditLimit = true;
    }

    this._isSaving = true;
    try {
      const { error } = await MerchelloApi.updateCustomer(this._customer.id, dto);
      if (!this.#isConnected) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_updateFailedHeadline", "Update failed"),
            message: error.message,
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customerUpdatedHeadline", "Customer updated"),
          message: localizeTerm(this, "merchelloCustomers_customerUpdatedMessage", "Customer details have been updated."),
        },
      });

      await this.#workspaceContext?.reloadCustomer();
      void this._loadAllTags();
    } finally {
      if (this.#isConnected) {
        this._isSaving = false;
      }
    }
  }

  private _canSendAccountActivation(customer: CustomerDetailDto): boolean {
    if (this._isReadOnly || customer.memberKey || this._memberKey.trim()) {
      return false;
    }
    const email = customer.email?.trim().toLowerCase() ?? "";
    if (!email || !email.includes("@")) return false;
    if (email.endsWith("@imported.local") || email.endsWith(".invalid")) return false;
    return true;
  }

  private async _handleSendAccountActivation(): Promise<void> {
    if (!this._customer?.id || this._isReadOnly || this._isSendingAccountActivation) return;

    const customer = this._customer;
    const isResend = Boolean(customer.accountActivationInviteSentAtUtc);

    if (isResend) {
      if (!this.#modalManager) {
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message: localizeTerm(
              this,
              "merchelloCustomers_confirmModalUnavailable",
              "Confirmation dialog is unavailable right now. Refresh and try again.",
            ),
          },
        });
        return;
      }
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_resendActivationInviteHeadline", "Resend activation invite"),
          content: localizeTerm(
            this,
            "merchelloCustomers_resendActivationInviteConfirm",
            "Send a new account activation link to %0%? Any previously issued activation link will be invalidated.",
            customer.email,
          ),
          confirmLabel: localizeTerm(this, "merchelloCustomers_resendActivationInvite", "Resend activation invite"),
          color: "positive",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
    }

    if (!this.#isConnected) return;
    if (!(await this._confirmDiscardUnsavedEdits())) return;
    if (!this.#isConnected) return;

    this._isSendingAccountActivation = true;
    try {
      const { data, error } = await MerchelloApi.sendCustomerAccountActivationInvite(customer.id);
      if (!this.#isConnected) return;

      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message:
              error?.message ||
              localizeTerm(this, "merchelloCustomers_activationSendFailed", "Unable to send account activation invites."),
          },
        });
        return;
      }

      if (data.sentCount > 0) {
        this.#notificationContext?.peek(data.emailTemplateWarning ? "warning" : "positive", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_activationInviteSentHeadline", "Activation invite sent"),
            message:
              data.emailTemplateWarning ||
              localizeTerm(
                this,
                "merchelloCustomers_activationInviteSentMessage",
                "A signed single-use account activation email has been sent to %0%.",
                customer.email,
              ),
          },
        });
        await this.#workspaceContext?.reloadCustomer();
      } else {
        const reason =
          data.skippedAlreadyLinkedCount > 0
            ? localizeTerm(this, "merchelloCustomers_activationSkippedAlreadyLinkedReason", "This customer already has a linked member account.")
            : data.errors?.[0] ||
              localizeTerm(
                this,
                "merchelloCustomers_activationCustomerNotEligible",
                "This customer is not eligible for an account activation invite (an account may already exist for this email).",
              );
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_activationInviteSkippedHeadline", "Invitation not sent"),
            message: reason,
          },
        });
      }
    } finally {
      if (this.#isConnected) {
        this._isSendingAccountActivation = false;
      }
    }
  }

  private async _handleResendMarketingConfirmation(): Promise<void> {
    if (!this._customer?.id || this._isReadOnly || this._isResendingConfirmation) return;
    if (!(await this._confirmDiscardUnsavedEdits())) return;
    if (!this.#isConnected) return;
    this._isResendingConfirmation = true;
    try {
      const { error } = await MerchelloApi.resendMarketingConfirmation(this._customer.id);
      if (!this.#isConnected) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message:
              error.message ||
              localizeTerm(this, "merchelloCustomers_marketingConfirmationResendFailed", "Failed to resend marketing confirmation email."),
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_marketingConfirmationResentHeadline", "Confirmation email sent"),
          message: localizeTerm(
            this,
            "merchelloCustomers_marketingConfirmationResentMessage",
            "A new marketing confirmation email has been sent to %0%. Any previous confirmation links are now superseded.",
            this._customer.email,
          ),
        },
      });
      await this.#workspaceContext?.reloadCustomer();
    } finally {
      if (this.#isConnected) {
        this._isResendingConfirmation = false;
      }
    }
  }

  private async _handleCancelPendingMarketing(): Promise<void> {
    if (!this._customer?.id || this._isReadOnly || this._isCancellingPendingMarketing) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_cancelPendingMarketing", "Cancel pending opt-in"),
          content: localizeTerm(
            this,
            "merchelloCustomers_cancelPendingMarketingConfirm",
            "Cancel the pending marketing double opt-in for %0%? Outstanding confirmation links will be invalidated.",
            this._customer.email,
          ),
          confirmLabel: localizeTerm(this, "merchelloCustomers_cancelPendingMarketing", "Cancel pending opt-in"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
    }

    if (!this.#isConnected) return;
    if (!(await this._confirmDiscardUnsavedEdits())) return;
    if (!this.#isConnected) return;

    this._isCancellingPendingMarketing = true;
    try {
      const { error } = await MerchelloApi.updateCustomer(this._customer.id, {
        acceptsMarketing: false,
        cancelPendingMarketingConfirmation: true,
      });
      if (!this.#isConnected) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_updateFailedHeadline", "Update failed"),
            message: error.message,
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_pendingOptInCancelledHeadline", "Pending opt-in cancelled"),
          message: localizeTerm(
            this,
            "merchelloCustomers_pendingOptInCancelledMessage",
            "The pending marketing confirmation has been cancelled.",
          ),
        },
      });
      await this.#workspaceContext?.reloadCustomer();
    } finally {
      if (this.#isConnected) {
        this._isCancellingPendingMarketing = false;
      }
    }
  }

  // =====================================================
  // Saved Address CRUD (Sidebar Modal)
  // =====================================================

  private async _handleOpenAddressModal(address?: CustomerAddressDto): Promise<void> {
    const customerId = this._customer?.id;
    if (!customerId || this._isReadOnly || !this.#modalManager) return;
    this._addressActionError = null;
    const defaultName = [this._firstName, this._lastName].filter(Boolean).join(" ").trim();

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_ADDRESS_MODAL, {
      data: {
        customerId,
        address,
        defaultName,
        defaultPhone: this._phone,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !result?.isSaved) return;

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_addressSavedHeadline", "Address saved"),
        message: result.isUpdated
          ? localizeTerm(this, "merchelloCustomers_addressUpdatedMessage", "Saved address updated.")
          : localizeTerm(this, "merchelloCustomers_addressAddedMessage", "Saved address added."),
      },
    });
    await this._reloadAddressesOnly(customerId);
  }

  private async _handleSetDefaultAddress(addr: CustomerAddressDto): Promise<void> {
    const customerId = this._customer?.id;
    if (!customerId || this._isReadOnly || this._busyAddressId) return;
    this._busyAddressId = addr.id;
    this._addressActionError = null;
    try {
      const { error } = await MerchelloApi.updateCustomerAddress(customerId, addr.id, {
        addressType: addr.addressType,
        isDefault: true,
      });
      if (!this.#isConnected) return;
      if (error) {
        this._addressActionError = error.message;
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_addressSavedHeadline", "Address saved"),
          message: localizeTerm(this, "merchelloCustomers_addressDefaultUpdatedMessage", "Default address updated."),
        },
      });
      await this._reloadAddressesOnly(customerId);
    } finally {
      if (this.#isConnected) {
        this._busyAddressId = null;
      }
    }
  }

  private async _handleDeleteAddress(addr: CustomerAddressDto): Promise<void> {
    const customerId = this._customer?.id;
    if (!customerId || this._isReadOnly || this._busyAddressId) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_deleteAddressHeadline", "Delete address"),
          content: localizeTerm(
            this,
            "merchelloCustomers_deleteAddressConfirmMessage",
            "Delete %0%? This saved address will be permanently removed.",
            addr.label || addr.addressOne || this._getAddressTypeLabel(addr.addressTypeLabel, addr.addressType),
          ),
          confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
    }

    if (!this.#isConnected) return;
    this._busyAddressId = addr.id;
    this._addressActionError = null;
    try {
      const { error } = await MerchelloApi.deleteCustomerAddress(customerId, addr.id);
      if (!this.#isConnected) return;
      if (error) {
        this._addressActionError = error.message;
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_addressDeletedHeadline", "Address deleted"),
          message: localizeTerm(this, "merchelloCustomers_addressDeletedMessage", "Saved address removed."),
        },
      });
      await this._reloadAddressesOnly(customerId);
    } finally {
      if (this.#isConnected) {
        this._busyAddressId = null;
      }
    }
  }

  private async _reloadAddressesOnly(customerId: string): Promise<void> {
    const { data } = await MerchelloApi.getCustomerAddresses(customerId);
    if (!this.#isConnected || !data) return;
    this._addresses = data;
  }

  private _getAddressTypeLabel(label: string | null | undefined, type: number): string {
    const normalized = label?.trim().toLowerCase();
    if (normalized === "billing" || type === 1) {
      return localizeTerm(this, "merchelloCustomers_addressTypeBilling", "Billing");
    }
    if (normalized === "shipping" || type === 2) {
      return localizeTerm(this, "merchelloCustomers_addressTypeShipping", "Shipping");
    }
    return localizeTerm(this, "merchelloCustomers_addressTypeBoth", "Billing & shipping");
  }

  // =====================================================
  // Saved Payment Methods, Statements, Privacy & Lifecycle
  // =====================================================

  private async _handleRevokePaymentMethod(pm: CustomerSavedPaymentMethodDto): Promise<void> {
    if (!this._customer?.id || !this._canErase || this._isAnonymized || this._revokingPaymentMethodId) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_revokePaymentMethodHeadline", "Revoke saved payment method"),
          content: localizeTerm(
            this,
            "merchelloCustomers_revokePaymentMethodConfirm",
            "Remove %0% from this customer and revoke the vaulted token at the payment provider. This cannot be undone.",
            pm.displayLabel || `${pm.cardBrand ?? pm.methodTypeLabel} ${pm.last4 ? `•••• ${pm.last4}` : ""}`.trim(),
          ),
          confirmLabel: localizeTerm(this, "merchelloCustomers_revoke", "Revoke"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
    }

    if (!this.#isConnected) return;
    if (!(await this._confirmDiscardUnsavedEdits())) return;
    if (!this.#isConnected) return;
    this._revokingPaymentMethodId = pm.id;
    try {
      const { error } = await MerchelloApi.revokeCustomerPaymentMethod(this._customer.id, pm.id);
      if (!this.#isConnected) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message: error.message,
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_paymentMethodRevokedHeadline", "Payment method revoked"),
          message: localizeTerm(this, "merchelloCustomers_paymentMethodRevokedMessage", "The saved payment method has been removed."),
        },
      });
      await this.#workspaceContext?.reloadCustomer();
    } finally {
      if (this.#isConnected) {
        this._revokingPaymentMethodId = null;
      }
    }
  }

  private async _handleGenerateStatement(): Promise<void> {
    if (!this._customer?.id || !this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_GENERATE_STATEMENT_MODAL, {
      data: {
        customerId: this._customer.id,
        customerName: this._getDisplayName(),
        currencyCode: this._customer.outstandingBalance?.currencyCode ?? this._getEffectiveCurrency(),
      },
    });
    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.downloaded) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_statementGenerated", "Statement generated"),
          message: localizeTerm(
            this,
            "merchelloOrders_statementDownloadedMessage",
            "PDF statement downloaded for %0%.",
            this._getDisplayName(),
          ),
        },
      });
    }
  }

  private async _handleExportDsar(): Promise<void> {
    if (!this._customer?.id || !this.#modalManager) return;
    this.#modalManager.open(this, MERCHELLO_CUSTOMER_DSAR_MODAL, {
      data: { customer: this._customer },
    });
  }

  private async _handleMergeCustomer(): Promise<void> {
    if (!this._customer?.id || !this.#modalManager || this._isReadOnly) return;
    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_MERGE_MODAL, {
      data: { sourceCustomer: this._customer },
    });
    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isMerged) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customersMergedHeadline", "Customers merged"),
          message: localizeTerm(this, "merchelloCustomers_customersMergedDetailMessage", "Customer records have been merged into the surviving profile."),
        },
      });
      this.#saveShortcut?.allowNextNavigation();
      navigateToCustomersList();
    }
  }

  private async _handleEraseCustomer(): Promise<void> {
    if (!this._customer?.id || !this.#modalManager || this._isAnonymized) return;
    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_ERASE_MODAL, {
      data: { customer: this._customer },
    });
    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isErased) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customerAnonymisedHeadline", "Customer anonymised"),
          message: localizeTerm(this, "merchelloCustomers_customerAnonymisedMessage", "Customer PII has been scrubbed and financial totals preserved."),
        },
      });
      await this.#workspaceContext?.reloadCustomer();
    }
  }

  private async _handleDeleteCustomer(): Promise<void> {
    if (!this._customer?.id || !this._canErase || this._isDeleting || (this._customer.orderCount ?? 0) > 0) return;
    const displayName = this._getDisplayName();

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_permanentlyDeleteCustomer", "Permanently delete customer"),
          content: localizeTerm(
            this,
            "merchelloCustomers_deleteCustomerConfirmMessage",
            "Permanently delete %0%? This revokes any saved payment methods and removes the customer record. Customers with orders or financial history cannot be hard-deleted and must use GDPR Anonymisation instead.",
            displayName,
          ),
          confirmLabel: localizeTerm(this, "merchelloCustomers_deleteCustomer", "Delete customer"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
    }

    if (!this.#isConnected) return;
    this._isDeleting = true;
    try {
      const { data, error } = await MerchelloApi.deleteCustomer(this._customer.id);
      if (!this.#isConnected) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_deleteFailedHeadline", "Delete failed"),
            message: error.message,
          },
        });
        return;
      }

      const warnings = getCustomerDeleteWarnings(data);
      if (warnings.length > 0 && this.#modalManager) {
        await showCustomerDeleteWarnings(this, this.#modalManager, warnings);
        if (!this.#isConnected) return;
      } else {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_customerDeletedHeadline", "Customer deleted"),
            message: localizeTerm(this, "merchelloCustomers_customerDeletedMessage", "The customer record has been permanently deleted."),
          },
        });
      }

      this.#saveShortcut?.allowNextNavigation();
      navigateToCustomersList();
    } finally {
      if (this.#isConnected) {
        this._isDeleting = false;
      }
    }
  }

  private _formatOptInLevel(level?: string | null, newAcceptsMarketing?: boolean | null): string {
    switch (level?.trim().toLowerCase()) {
      case "confirmedoptin":
        return localizeTerm(this, "merchelloCustomers_marketingOptInConfirmed", "Confirmed opt-in");
      case "singleoptin":
        return localizeTerm(this, "merchelloCustomers_marketingOptInSingle", "Single opt-in");
      case "pendingconfirmation":
        return localizeTerm(this, "merchelloCustomers_marketingOptInPending", "Pending confirmation");
      case "unknown":
        return newAcceptsMarketing
          ? localizeTerm(this, "merchelloCustomers_marketingOptedIn", "Opted in")
          : localizeTerm(this, "merchelloCustomers_marketingStatusNotSubscribed", "Not subscribed");
      default:
        return (
          level ||
          (newAcceptsMarketing
            ? localizeTerm(this, "merchelloCustomers_marketingOptedIn", "Opted in")
            : localizeTerm(this, "merchelloCustomers_marketingStatusNotSubscribed", "Not subscribed"))
        );
    }
  }

  private _formatPaymentMethodType(label?: string | null): string {
    switch (label?.trim().toLowerCase()) {
      case "card":
        return localizeTerm(this, "merchelloCustomers_paymentMethodCard", "Card");
      case "paypal":
        return localizeTerm(this, "merchelloCustomers_paymentMethodPayPal", "PayPal");
      case "bank account":
      case "bankaccount":
        return localizeTerm(this, "merchelloCustomers_paymentMethodBankAccount", "Bank account");
      case "apple pay":
      case "applepay":
        return localizeTerm(this, "merchelloCustomers_paymentMethodApplePay", "Apple Pay");
      case "google pay":
      case "googlepay":
        return localizeTerm(this, "merchelloCustomers_paymentMethodGooglePay", "Google Pay");
      case "sepa debit":
      case "sepadebit":
        return localizeTerm(this, "merchelloCustomers_paymentMethodSepaDebit", "SEPA Debit");
      case "other":
        return localizeTerm(this, "merchelloCommon_other", "Other");
      default:
        return label || localizeTerm(this, "merchelloCustomers_paymentMethod", "Payment method");
    }
  }

  private _formatGiftCardType(label?: string | null): string {
    switch (label?.trim().toLowerCase()) {
      case "store credit":
      case "storecredit":
        return localizeTerm(this, "merchelloCustomers_storeCreditBalance", "Store credit");
      case "digital":
      case "digital gift card":
        return localizeTerm(this, "merchelloCustomers_giftCardTypeDigital", "Digital gift card");
      case "physical":
      case "physical gift card":
        return localizeTerm(this, "merchelloCustomers_giftCardTypePhysical", "Physical gift card");
      default:
        return label || localizeTerm(this, "merchelloCustomers_giftCard", "Gift card");
    }
  }

  private _formatGiftCardRelationship(relationship?: string | null): string {
    switch (relationship?.trim().toLowerCase()) {
      case "issued":
        return localizeTerm(this, "merchelloCustomers_giftCardRoleIssued", "Issued");
      case "purchased":
        return localizeTerm(this, "merchelloCustomers_giftCardRolePurchased", "Purchased");
      case "recipient":
        return localizeTerm(this, "merchelloCustomers_giftCardRoleRecipient", "Recipient");
      default:
        return relationship || "—";
    }
  }

  private _formatProviderAlias(alias?: string | null): string {
    const normalized = alias?.trim().toLowerCase() ?? "";
    if (!normalized) return "—";
    const knownProviders: Record<string, string> = {
      stripe: "Stripe",
      paypal: "PayPal",
      braintree: "Braintree",
      worldpay: "Worldpay",
      square: "Square",
      adyen: "Adyen",
      mollie: "Mollie",
      klarna: "Klarna",
      authorizenet: "Authorize.Net",
      "authorize-net": "Authorize.Net",
      amazonpay: "Amazon Pay",
      "amazon-pay": "Amazon Pay",
      applepay: "Apple Pay",
      googlepay: "Google Pay",
      manual: localizeTerm(this, "merchelloCommon_manual", "Manual"),
      purchaseorder: localizeTerm(this, "merchelloCustomers_providerPurchaseOrder", "Purchase Order"),
      "purchase-order": localizeTerm(this, "merchelloCustomers_providerPurchaseOrder", "Purchase Order"),
    };
    if (knownProviders[normalized]) {
      return knownProviders[normalized];
    }
    return normalized
      .split(/[-_.]+/)
      .filter(Boolean)
      .map((part) => part.charAt(0).toUpperCase() + part.slice(1))
      .join(" ");
  }

  private _formatEmailTopic(topic?: string | null): string {
    const normalized = topic?.trim().toLowerCase() ?? "";
    if (!normalized) return "—";
    const knownTopics: Record<string, string> = {
      "order.created": localizeTerm(this, "merchelloCustomers_topicOrderCreated", "Order confirmation"),
      "order.paid": localizeTerm(this, "merchelloCustomers_topicOrderPaid", "Payment confirmation"),
      "order.shipped": localizeTerm(this, "merchelloCustomers_topicOrderShipped", "Shipment notification"),
      "order.cancelled": localizeTerm(this, "merchelloCustomers_topicOrderCancelled", "Order cancelled"),
      "order.refunded": localizeTerm(this, "merchelloCustomers_topicOrderRefunded", "Refund confirmation"),
      "invoice.created": localizeTerm(this, "merchelloCustomers_topicInvoiceCreated", "Invoice created"),
      "invoice.paid": localizeTerm(this, "merchelloCustomers_topicInvoicePaid", "Invoice paid"),
      "invoice.reminder": localizeTerm(this, "merchelloCustomers_topicInvoiceReminder", "Invoice reminder"),
      "customer.account_activation": localizeTerm(this, "merchelloCustomers_topicAccountActivation", "Account activation"),
      "customer.marketing_confirmation": localizeTerm(this, "merchelloCustomers_topicMarketingConfirmation", "Marketing opt-in confirmation"),
      "inventory.back_in_stock": localizeTerm(this, "merchelloCustomers_topicBackInStock", "Back in stock alert"),
      "abandoned_checkout.first": localizeTerm(this, "merchelloCustomers_topicAbandonedCheckout", "Abandoned checkout recovery"),
      "abandoned_checkout.reminder": localizeTerm(this, "merchelloCustomers_topicAbandonedCheckout", "Abandoned checkout recovery"),
      "gift_card.issued": localizeTerm(this, "merchelloCustomers_topicGiftCardIssued", "Gift card issued"),
      "return.requested": localizeTerm(this, "merchelloCustomers_topicReturnRequested", "Return requested"),
      "return.approved": localizeTerm(this, "merchelloCustomers_topicReturnApproved", "Return approved"),
      "return.completed": localizeTerm(this, "merchelloCustomers_topicReturnCompleted", "Return completed"),
      "subscription.created": localizeTerm(this, "merchelloCustomers_topicSubscriptionCreated", "Subscription started"),
      "subscription.renewed": localizeTerm(this, "merchelloCustomers_topicSubscriptionRenewed", "Subscription renewed"),
      "subscription.cancelled": localizeTerm(this, "merchelloCustomers_topicSubscriptionCancelled", "Subscription cancelled"),
      "subscription.payment_failed": localizeTerm(this, "merchelloCustomers_topicSubscriptionPaymentFailed", "Subscription payment failed"),
    };
    if (knownTopics[normalized]) {
      return knownTopics[normalized];
    }
    return normalized
      .split(/[._-]+/)
      .filter(Boolean)
      .map((part) => part.charAt(0).toUpperCase() + part.slice(1))
      .join(" ");
  }

  private _formatEntityType(entityType?: string | null): string {
    switch (entityType?.trim().toLowerCase()) {
      case "customer":
        return localizeTerm(this, "merchelloCustomers_customer", "Customer");
      case "invoice":
      case "order":
        return localizeTerm(this, "merchelloOrders_order", "Order");
      case "shipment":
        return localizeTerm(this, "merchelloOrders_shipment", "Shipment");
      case "payment":
        return localizeTerm(this, "merchelloOrders_payment", "Payment");
      case "return":
        return localizeTerm(this, "merchelloReturns_return", "Return");
      case "subscription":
        return localizeTerm(this, "merchelloSubscriptions_subscription", "Subscription");
      case "abandonedcheckout":
        return localizeTerm(this, "merchelloCustomers_abandonedCheckout", "Abandoned checkout");
      case "giftcard":
        return localizeTerm(this, "merchelloCustomers_giftCard", "Gift card");
      case "draftorder":
        return localizeTerm(this, "merchelloDraftOrders_draftOrder", "Draft order");
      default:
        return entityType || "—";
    }
  }

  // =====================================================
  // Render Helpers
  // =====================================================

  private _renderKpiStrip(): unknown {
    const c = this._customer!;
    const currency = this._getEffectiveCurrency();
    const outstanding = c.outstandingBalance;
    const hasStoreCredit = (c.totalStoreCreditBalance ?? 0) > 0;
    const hasGiftCardBalance = (c.totalGiftCardBalance ?? 0) > 0;
    const hasOutstanding = Boolean(outstanding && outstanding.totalOutstanding > 0);
    const showCreditCard = !hasOutstanding || hasStoreCredit || hasGiftCardBalance;

    return html`
      <div class="kpi-grid">
        <div class="kpi-card">
          <span class="kpi-label">${localizeTerm(this, "merchelloCustomers_lifetimeSpend", "Lifetime spend (LTV)")}</span>
          <span class="kpi-value numeric">${formatCurrency(c.totalSpend ?? 0, currency)}</span>
          <span class="kpi-sub">
            ${c.firstOrderDate
              ? localizeTerm(this, "merchelloCustomers_firstOrderOn", "First order %0%", formatShortDate(c.firstOrderDate))
              : localizeTerm(this, "merchelloCustomers_customerSinceDate", "Customer since %0%", formatShortDate(c.dateCreated))}
          </span>
        </div>

        <div class="kpi-card">
          <span class="kpi-label">${localizeTerm(this, "merchelloCustomers_fieldAverageOrderValue", "Average order value")}</span>
          <span class="kpi-value numeric">${formatCurrency(c.averageOrderValue ?? 0, currency)}</span>
          <span class="kpi-sub">
            ${c.lastOrderDate
              ? localizeTerm(this, "merchelloCustomers_lastOrderOn", "Last order %0%", formatShortDate(c.lastOrderDate))
              : localizeTerm(this, "merchelloCustomers_noOrdersYet", "No orders yet")}
          </span>
        </div>

        <div class="kpi-card">
          <span class="kpi-label">${localizeTerm(this, "merchello_orders", "Orders")}</span>
          <span class="kpi-value numeric">${formatNumber(c.orderCount ?? 0, 0)}</span>
          <span class="kpi-sub">
            ${c.cancelledOrderCount > 0
              ? localizeTerm(this, "merchelloCustomers_cancelledOrdersCount", "%0% cancelled", formatNumber(c.cancelledOrderCount, 0))
              : localizeTerm(this, "merchelloCustomers_activeAndCompleted", "Active & completed")}
          </span>
        </div>

        ${hasOutstanding && outstanding
          ? html`
              <div class="kpi-card">
                <span class="kpi-label">${localizeTerm(this, "merchello_outstanding", "Outstanding")}</span>
                <span class="kpi-value numeric ${outstanding.overdueCount > 0 ? "kpi-value--danger" : ""}">
                  ${formatCurrency(outstanding.totalOutstanding, outstanding.currencyCode || currency)}
                </span>
                <span class="kpi-sub">
                  ${outstanding.overdueCount > 0
                    ? localizeTerm(this, "merchelloCustomers_overdueAmountCount", "%0% overdue", formatCurrency(outstanding.totalOverdue, outstanding.currencyCode || currency))
                    : localizeTerm(this, "merchelloCustomers_unpaidInvoiceCount", "%0% unpaid", formatNumber(outstanding.invoiceCount, 0))}
                </span>
              </div>
            `
          : nothing}

        ${showCreditCard
          ? html`
              <div class="kpi-card">
                <span class="kpi-label">
                  ${hasStoreCredit || !hasGiftCardBalance
                    ? localizeTerm(this, "merchelloCustomers_storeCreditBalance", "Store credit")
                    : localizeTerm(this, "merchelloCustomers_giftCardBalance", "Gift card balance")}
                </span>
                <span class="kpi-value numeric">
                  ${formatCurrency(hasStoreCredit || !hasGiftCardBalance ? (c.totalStoreCreditBalance ?? 0) : c.totalGiftCardBalance, currency)}
                </span>
                <span class="kpi-sub">
                  ${hasStoreCredit && hasGiftCardBalance
                    ? localizeTerm(this, "merchelloCustomers_giftCardBalanceAmount", "Gift cards: %0%", formatCurrency(c.totalGiftCardBalance, currency))
                    : hasStoreCredit || hasGiftCardBalance
                      ? localizeTerm(this, "merchelloCustomers_availableBalance", "Available balance")
                      : localizeTerm(this, "merchelloCustomers_noCreditBalance", "No credit balance")}
                </span>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderOrdersCard(): unknown {
    const c = this._customer!;
    const balance = c.outstandingBalance;
    const ordersHeadline =
      c.cancelledOrderCount > 0
        ? localizeTerm(
            this,
            "merchelloCustomers_ordersHeadlineWithCancelled",
            "Orders (%0%, %1% cancelled)",
            formatNumber(c.orderCount, 0),
            formatNumber(c.cancelledOrderCount, 0),
          )
        : localizeTerm(this, "merchelloCustomers_ordersHeadline", "Orders (%0%)", formatNumber(c.orderCount, 0));

    return html`
      <uui-box headline=${ordersHeadline}>
        ${balance && (c.hasAccountTerms || balance.invoiceCount > 0)
          ? html`
              <div class="account-banner">
                <div class="account-banner__info">
                  <strong>${localizeTerm(this, "merchelloCustomers_accountBalanceSummary", "Account balance")}</strong>
                  <span>
                    ${localizeTerm(this, "merchello_outstanding", "Outstanding")}:
                    <strong>${formatCurrency(balance.totalOutstanding, balance.currencyCode)}</strong>
                    ${balance.overdueCount > 0
                      ? html` · <span class="text-danger">${localizeTerm(this, "merchelloStatus_overdue", "Overdue")}: ${formatCurrency(balance.totalOverdue, balance.currencyCode)}</span>`
                      : nothing}
                    ${balance.creditLimit != null
                      ? html` · ${localizeTerm(this, "merchelloOrders_creditLimit", "Credit Limit")}: ${formatCurrency(balance.creditLimit, balance.currencyCode)}`
                      : nothing}
                  </span>
                </div>
                <div class="account-banner__actions">
                  ${balance.invoiceCount > 0
                    ? html`
                        <uui-button
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloOrders_viewOutstandingInvoices", "View Outstanding Invoices")}
                          @click=${() => navigateToOutstandingList({ customerId: c.id, accountCustomersOnly: false })}>
                          ${localizeTerm(this, "merchelloOrders_viewOutstandingInvoices", "View Outstanding Invoices")}
                        </uui-button>
                      `
                    : nothing}
                  ${this._canExport
                    ? html`
                        <uui-button
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloOrders_generateStatement", "Generate Statement")}
                          @click=${this._handleGenerateStatement}>
                          <uui-icon name="icon-document"></uui-icon>
                          ${localizeTerm(this, "merchelloOrders_generateStatement", "Generate Statement")}
                        </uui-button>
                      `
                    : nothing}
                </div>
              </div>
            `
          : nothing}

        ${this._isLoadingOrders
          ? html`<div class="inline-loading"><uui-loader></uui-loader></div>`
          : this._ordersError
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._ordersError}</span>
                  <uui-button compact look="secondary" label=${localizeTerm(this, "merchelloCommon_retry", "Retry")} @click=${() => void this._loadOrders(c.id)}>
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : this._orders.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-receipt-dollar"
                    headline=${localizeTerm(this, "merchelloOrders_emptyHeadline", "No orders found")}
                    message=${localizeTerm(this, "merchelloOrders_customerHasNoOrders", "This customer has no orders.")}>
                  </merchello-empty-state>
                `
              : html`
                  <merchello-order-table
                    .orders=${this._orders}
                    .columns=${COMPACT_ORDER_COLUMNS}
                    @order-click=${this._handleOrderClick}
                    @order-link-click=${(e: CustomEvent<OrderClickEventDetail>) => {
                      e.preventDefault();
                      this._handleOrderClick(e);
                    }}>
                  </merchello-order-table>
                  ${this._ordersTotalPages > 1
                    ? html`
                        <div class="pagination-wrap">
                          <merchello-pagination
                            .state=${this._getOrdersPaginationState()}
                            .disabled=${this._isLoadingOrders}
                            @page-change=${this._handleOrdersPageChange}>
                          </merchello-pagination>
                        </div>
                      `
                    : nothing}
                `}
      </uui-box>
    `;
  }

  private _renderAddressesCard(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_savedAddresses", "Saved addresses")}>
        ${!this._isReadOnly
          ? html`
              <uui-button
                slot="header-actions"
                compact
                look="secondary"
                label=${localizeTerm(this, "merchelloCustomers_addAddress", "Add address")}
                @click=${() => void this._handleOpenAddressModal()}>
                <uui-icon name="icon-add"></uui-icon>
                ${localizeTerm(this, "merchelloCustomers_addAddress", "Add address")}
              </uui-button>
            `
          : nothing}

        ${this._addressActionError
          ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._addressActionError}</span></div>`
          : nothing}

        ${this._addresses.length === 0
          ? html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noSavedAddresses", "No saved addresses recorded for this customer.")}</p>`
          : html`
              <div class="address-grid">
                ${this._addresses.map((addr) => {
                  const typeLabel = this._getAddressTypeLabel(addr.addressTypeLabel, addr.addressType);
                  const isBusy = this._busyAddressId === addr.id;
                  return html`
                    <div class="address-card">
                      <div class="address-card-header">
                        <div class="address-card-title">
                          <strong>${addr.label || typeLabel}</strong>
                          ${addr.label ? html`<uui-tag look="secondary">${typeLabel}</uui-tag>` : nothing}
                          ${addr.isDefault ? html`<uui-tag color="positive">${localizeTerm(this, "merchelloCommon_default", "Default")}</uui-tag>` : nothing}
                        </div>
                        ${!this._isReadOnly
                          ? html`
                              <div class="address-card-actions">
                                ${!addr.isDefault
                                  ? html`
                                      <uui-button
                                        compact
                                        look="secondary"
                                        label=${localizeTerm(this, "merchelloCustomers_setDefault", "Set default")}
                                        ?disabled=${isBusy}
                                        @click=${() => void this._handleSetDefaultAddress(addr)}>
                                        ${localizeTerm(this, "merchelloCustomers_setDefault", "Set default")}
                                      </uui-button>
                                    `
                                  : nothing}
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                  ?disabled=${isBusy}
                                  @click=${() => void this._handleOpenAddressModal(addr)}>
                                  ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                </uui-button>
                                <uui-button
                                  compact
                                  look="secondary"
                                  color="danger"
                                  label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                  ?disabled=${isBusy}
                                  @click=${() => void this._handleDeleteAddress(addr)}>
                                  <uui-icon name="icon-trash"></uui-icon>
                                  ${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                </uui-button>
                              </div>
                            `
                          : nothing}
                      </div>
                      <div class="address-lines">
                        ${addr.name ? html`<div>${addr.name}</div>` : nothing}
                        ${addr.company ? html`<div>${addr.company}</div>` : nothing}
                        ${addr.addressOne ? html`<div>${addr.addressOne}</div>` : nothing}
                        ${addr.addressTwo ? html`<div>${addr.addressTwo}</div>` : nothing}
                        <div>${[addr.townCity, addr.countyState, addr.postalCode].filter(Boolean).join(", ")}</div>
                        ${addr.country || addr.countryCode ? html`<div>${addr.country || addr.countryCode}</div>` : nothing}
                        ${addr.phone ? html`<div class="muted">${addr.phone}</div>` : nothing}
                      </div>
                    </div>
                  `;
                })}
              </div>
            `}
      </uui-box>
    `;
  }

  private _renderNotesCard(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_internalNotes", "Internal notes")}>
        <uui-textarea
          label=${localizeTerm(this, "merchelloCustomers_customerNotes", "Customer notes")}
          placeholder=${localizeTerm(this, "merchelloCustomers_notesPlaceholder", "Internal merchant notes about this customer")}
          .value=${this._notes}
          ?readonly=${this._isReadOnly}
          ?disabled=${this._isReadOnly}
          rows="4"
          @input=${(e: Event) => {
            this._notes = (e.target as HTMLTextAreaElement).value;
          }}>
        </uui-textarea>
      </uui-box>
    `;
  }

  private _renderProfileSidebar(): unknown {
    const c = this._customer!;
    const marketingMeta = getMarketingStatusMeta(this, c);
    const isPending = !c.acceptsMarketing && isPendingMarketingConfirmation(c.marketingOptInLevel);
    const currency = this._getEffectiveCurrency();

    const cultureOptions: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloCustomers_preferredCultureStoreDefault", "Store default"),
        value: "",
        selected: !this._preferredCulture,
      },
      ...this._configuredLanguages.map((lang) => ({
        name: `${lang.cultureName} (${lang.isoCode})`,
        value: lang.isoCode,
        selected: lang.isoCode.toLowerCase() === this._preferredCulture.toLowerCase(),
      })),
    ];

    if (
      this._preferredCulture &&
      !this._configuredLanguages.some((l) => l.isoCode.toLowerCase() === this._preferredCulture.toLowerCase())
    ) {
      cultureOptions.push({
        name: this._preferredCulture,
        value: this._preferredCulture,
        selected: true,
      });
    }

    return html`
      <!-- Profile & Identity -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_customerDetails", "Customer details")}>
        <div class="sidebar-form">
          <uui-form-layout-item>
            <uui-label slot="label" for="cd-email" required>${localizeTerm(this, "merchelloCustomers_emailAddress", "Email address")}</uui-label>
            <uui-input
              id="cd-email"
              type="email"
              label=${localizeTerm(this, "merchelloCustomers_emailAddress", "Email address")}
              .value=${this._email}
              ?readonly=${this._isReadOnly}
              ?disabled=${this._isReadOnly}
              ?invalid=${Boolean(this._fieldErrors.email)}
              @input=${(e: Event) => {
                this._email = (e.target as HTMLInputElement).value;
                if (this._fieldErrors.email) {
                  const { email: _, ...rest } = this._fieldErrors;
                  this._fieldErrors = rest;
                }
              }}>
            </uui-input>
            ${this._fieldErrors.email ? html`<div class="field-error" role="alert">${this._fieldErrors.email}</div>` : nothing}
          </uui-form-layout-item>

          <div class="form-grid-2">
            <uui-form-layout-item>
              <uui-label slot="label" for="cd-first-name">${localizeTerm(this, "merchelloCustomers_firstName", "First name")}</uui-label>
              <uui-input
                id="cd-first-name"
                label=${localizeTerm(this, "merchelloCustomers_firstName", "First name")}
                .value=${this._firstName}
                ?readonly=${this._isReadOnly}
                ?disabled=${this._isReadOnly}
                @input=${(e: Event) => {
                  this._firstName = (e.target as HTMLInputElement).value;
                }}>
              </uui-input>
            </uui-form-layout-item>
            <uui-form-layout-item>
              <uui-label slot="label" for="cd-last-name">${localizeTerm(this, "merchelloCustomers_lastName", "Last name")}</uui-label>
              <uui-input
                id="cd-last-name"
                label=${localizeTerm(this, "merchelloCustomers_lastName", "Last name")}
                .value=${this._lastName}
                ?readonly=${this._isReadOnly}
                ?disabled=${this._isReadOnly}
                @input=${(e: Event) => {
                  this._lastName = (e.target as HTMLInputElement).value;
                }}>
              </uui-input>
            </uui-form-layout-item>
          </div>

          <uui-form-layout-item>
            <uui-label slot="label" for="cd-phone">${localizeTerm(this, "merchelloCustomers_phoneNumber", "Phone number")}</uui-label>
            <uui-input
              id="cd-phone"
              label=${localizeTerm(this, "merchelloCustomers_phoneNumber", "Phone number")}
              .value=${this._phone}
              ?readonly=${this._isReadOnly}
              ?disabled=${this._isReadOnly}
              @input=${(e: Event) => {
                this._phone = (e.target as HTMLInputElement).value;
              }}>
            </uui-input>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label" for="cd-culture">${localizeTerm(this, "merchelloCustomers_preferredCulture", "Preferred language / culture")}</uui-label>
            <uui-select
              id="cd-culture"
              label=${localizeTerm(this, "merchelloCustomers_preferredCulture", "Preferred language / culture")}
              .options=${cultureOptions}
              ?disabled=${this._isReadOnly}
              @change=${(e: Event) => {
                this._preferredCulture = (e.target as HTMLSelectElement).value ?? "";
              }}>
            </uui-select>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label">${localizeTerm(this, "merchelloCustomers_linkedMember", "Linked member")}</uui-label>
            ${this._isReadOnly
              ? html`<div class="muted">${c.linkedMember ? `${c.linkedMember.name || c.linkedMember.username || c.linkedMember.email}` : this._memberKey ? localizeTerm(this, "merchelloCustomers_memberLinked", "Linked") : localizeTerm(this, "merchelloCustomers_memberGuest", "Guest")}</div>`
              : html`
                  <umb-input-member
                    .max=${1}
                    .value=${this._memberKey}
                    @change=${(e: Event) => {
                      const target = e.target as HTMLElement & { value?: string };
                      this._memberKey = target.value ?? "";
                    }}>
                  </umb-input-member>
                `}
            ${c.linkedMember && this._memberKey === this._originalMemberKey
              ? html`
                  <div class="member-meta">
                    ${c.linkedMember.username || c.linkedMember.email}
                    ${c.linkedMember.lastLoginDate
                      ? html` · ${localizeTerm(this, "merchelloCustomers_lastLogin", "Last login %0%", formatShortDate(c.linkedMember.lastLoginDate))}`
                      : nothing}
                    ${c.accountActivatedAtUtc
                      ? html` · ${localizeTerm(this, "merchelloCustomers_accountActivatedOn", "Activated %0%", formatShortDate(c.accountActivatedAtUtc))}`
                      : nothing}
                  </div>
                `
              : nothing}
            ${!c.memberKey && !this._isAnonymized
              ? html`
                  <div class="member-meta">
                    ${c.accountActivationInviteSentAtUtc
                      ? localizeTerm(
                          this,
                          "merchelloCustomers_activationInviteLastSent",
                          "Activation invite sent %0%",
                          formatDateTime(c.accountActivationInviteSentAtUtc),
                        )
                      : localizeTerm(
                          this,
                          "merchelloCustomers_activationNoInviteSent",
                          "No account activation invite sent yet.",
                        )}
                  </div>
                `
              : nothing}
            ${this._canSendAccountActivation(c)
              ? html`
                  <div class="pending-actions">
                    <uui-button
                      compact
                      look="secondary"
                      label=${c.accountActivationInviteSentAtUtc
                        ? localizeTerm(this, "merchelloCustomers_resendActivationInvite", "Resend activation invite")
                        : localizeTerm(this, "merchelloCustomers_sendActivationInvite", "Send activation invite")}
                      .state=${this._isSendingAccountActivation ? "waiting" : undefined}
                      ?disabled=${this._isSendingAccountActivation}
                      @click=${this._handleSendAccountActivation}>
                      <uui-icon name="icon-message"></uui-icon>
                      ${this._isSendingAccountActivation
                        ? localizeTerm(this, "merchelloCustomers_sendingActivationInvite", "Sending invite...")
                        : c.accountActivationInviteSentAtUtc
                          ? localizeTerm(this, "merchelloCustomers_resendActivationInvite", "Resend activation invite")
                          : localizeTerm(this, "merchelloCustomers_sendActivationInvite", "Send activation invite")}
                    </uui-button>
                  </div>
                `
              : nothing}
          </uui-form-layout-item>

          <div class="toggle-row">
            <div>
              <strong>${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}</strong>
              <div class="muted">${localizeTerm(this, "merchelloCustomers_flaggedCustomerDescription", "Use for customers that need manual review.")}</div>
            </div>
            <uui-toggle
              label=${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}
              .checked=${this._isFlagged}
              ?disabled=${this._isReadOnly}
              @change=${(e: Event) => {
                this._isFlagged = (e.target as HTMLInputElement).checked;
              }}>
              <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </div>
      </uui-box>

      <!-- Organization: Tags & Segments -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_organizationHeadline", "Tags & segments")}>
        <div class="sidebar-form">
          <div class="sidebar-subsection">
            <span class="subsection-label">${localizeTerm(this, "merchelloCommon_tags", "Tags")}</span>
            ${this._isReadOnly
              ? this._tags.length > 0
                ? html`<div class="tag-chips">${this._tags.map((t) => html`<uui-tag look="secondary">${t}</uui-tag>`)}</div>`
                : html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noTagsAssigned", "No tags assigned.")}</p>`
              : html`
                  <merchello-tag-input
                    .tags=${this._tags}
                    .suggestions=${this._allTags}
                    label=${localizeTerm(this, "merchelloCommon_tags", "Tags")}
                    placeholder=${localizeTerm(this, "merchelloCustomers_addTagPlaceholder", "Add tag")}
                    @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                      this._tags = e.detail.tags;
                    }}>
                  </merchello-tag-input>
                `}
          </div>

          <div class="sidebar-divider"></div>

          <div class="sidebar-subsection">
            <span class="subsection-label">${localizeTerm(this, "merchello_segments", "Segments")}</span>
            ${c.segments.length === 0
              ? html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noSegmentsAssigned", "This customer does not belong to any active segments.")}</p>`
              : html`
                  <div class="segment-chips">
                    ${c.segments.map(
                      (seg) => html`
                        <a class="segment-chip segment-chip--${seg.segmentType === "Automated" ? "automated" : "manual"}" href=${getSegmentDetailHref(seg.id)}>
                          ${seg.name}
                        </a>
                      `,
                    )}
                  </div>
                `}
          </div>
        </div>
      </uui-box>

      <!-- Marketing Consent -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_marketingColumn", "Marketing")}>
        <div class="sidebar-form">
          <div class="marketing-header">
            <span class="marketing-badge marketing-badge--${marketingMeta.variant}">${marketingMeta.label}</span>
          </div>
          ${c.acceptsMarketingUpdatedAtUtc || c.marketingConsentSource
            ? html`
                <div class="marketing-meta">
                  ${c.marketingConsentSource
                    ? html`<div>${localizeTerm(this, "merchelloCustomers_marketingConsentSource", "Source")}: <strong>${formatMarketingConsentSource(this, c.marketingConsentSource)}</strong></div>`
                    : nothing}
                  ${c.acceptsMarketingUpdatedAtUtc
                    ? html`<div>${localizeTerm(this, "merchelloCustomers_marketingConsentUpdated", "Updated")}: ${formatDateTime(c.acceptsMarketingUpdatedAtUtc)}</div>`
                    : nothing}
                </div>
              `
            : nothing}

          <div class="toggle-row">
            <div>
              <strong>${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}</strong>
              <div class="muted">${localizeTerm(this, "merchelloCustomers_acceptsMarketingDescription", "Customer opted in to marketing messages.")}</div>
            </div>
            <uui-toggle
              label=${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}
              .checked=${this._acceptsMarketing}
              ?disabled=${this._isReadOnly}
              @change=${(e: Event) => {
                this._acceptsMarketing = (e.target as HTMLInputElement).checked;
              }}>
              <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}</uui-visually-hidden>
            </uui-toggle>
          </div>

          ${isPending && !this._isReadOnly
            ? html`
                <div class="pending-actions">
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_resendMarketingConfirmation", "Resend confirmation email")}
                    ?disabled=${this._isResendingConfirmation}
                    @click=${this._handleResendMarketingConfirmation}>
                    ${this._isResendingConfirmation
                      ? localizeTerm(this, "merchelloCustomers_resendingMarketingConfirmation", "Sending...")
                      : localizeTerm(this, "merchelloCustomers_resendMarketingConfirmation", "Resend confirmation email")}
                  </uui-button>
                  <uui-button
                    compact
                    look="secondary"
                    color="warning"
                    label=${localizeTerm(this, "merchelloCustomers_cancelPendingMarketing", "Cancel pending opt-in")}
                    ?disabled=${this._isCancellingPendingMarketing}
                    @click=${this._handleCancelPendingMarketing}>
                    ${localizeTerm(this, "merchelloCustomers_cancelPendingMarketing", "Cancel pending opt-in")}
                  </uui-button>
                </div>
              `
            : nothing}
        </div>
      </uui-box>

      <!-- Tax & Account Terms -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_accountTermsAndTaxExemption", "Account terms & tax exemption")}>
        <div class="sidebar-form">
          <div class="toggle-row">
            <div>
              <strong>${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}</strong>
              <div class="muted">${localizeTerm(this, "merchelloCustomers_taxExemptDescription", "Exempt this customer from tax calculation where supported.")}</div>
            </div>
            <uui-toggle
              label=${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}
              .checked=${this._taxExempt}
              ?disabled=${this._isReadOnly}
              @change=${(e: Event) => {
                this._taxExempt = (e.target as HTMLInputElement).checked;
              }}>
              <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}</uui-visually-hidden>
            </uui-toggle>
          </div>

          ${this._taxExempt
            ? html`
                <uui-form-layout-item>
                  <uui-label slot="label" for="cd-tax-exemption">${localizeTerm(this, "merchelloCustomers_taxExemptionNumber", "Tax exemption certificate / ID")}</uui-label>
                  <uui-input
                    id="cd-tax-exemption"
                    label=${localizeTerm(this, "merchelloCustomers_taxExemptionNumberLabel", "Tax exemption certificate or ID")}
                    placeholder=${localizeTerm(this, "merchelloCustomers_taxExemptionNumberPlaceholder", "e.g., VAT-123456 or EXEMPT-2026")}
                    .value=${this._taxExemptionNumber}
                    ?readonly=${this._isReadOnly}
                    ?disabled=${this._isReadOnly}
                    @input=${(e: Event) => {
                      this._taxExemptionNumber = (e.target as HTMLInputElement).value;
                    }}>
                  </uui-input>
                </uui-form-layout-item>
              `
            : nothing}

          <div class="toggle-row">
            <div>
              <strong>${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}</strong>
              <div class="muted">${localizeTerm(this, "merchelloCustomers_allowAccountTermsDescription", "Allow this customer to order with payment terms.")}</div>
            </div>
            <uui-toggle
              label=${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}
              .checked=${this._hasAccountTerms}
              ?disabled=${this._isReadOnly}
              @change=${(e: Event) => {
                this._hasAccountTerms = (e.target as HTMLInputElement).checked;
              }}>
              <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}</uui-visually-hidden>
            </uui-toggle>
          </div>

          ${this._hasAccountTerms
            ? html`
                <div class="form-grid-2">
                  <uui-form-layout-item>
                    <uui-label slot="label" for="cd-terms-days">${localizeTerm(this, "merchelloCustomers_paymentTermsDays", "Payment terms (days)")}</uui-label>
                    <uui-input
                      id="cd-terms-days"
                      type="number"
                      min="1"
                      max="365"
                      label=${localizeTerm(this, "merchelloCustomers_paymentTermsDaysLabel", "Payment terms in days")}
                      .value=${this._paymentTermsDays}
                      ?readonly=${this._isReadOnly}
                      ?disabled=${this._isReadOnly}
                      ?invalid=${Boolean(this._fieldErrors.paymentTermsDays)}
                      @input=${(e: Event) => {
                        this._paymentTermsDays = (e.target as HTMLInputElement).value;
                      }}>
                    </uui-input>
                    ${this._fieldErrors.paymentTermsDays ? html`<div class="field-error" role="alert">${this._fieldErrors.paymentTermsDays}</div>` : nothing}
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label" for="cd-credit-limit">
                      ${localizeTerm(this, "merchelloCustomers_creditLimitWithCurrency", "Credit limit (%0%)", currency)}
                    </uui-label>
                    <uui-input
                      id="cd-credit-limit"
                      type="number"
                      min="0"
                      step=${getCurrencyStep(currency)}
                      label=${localizeTerm(this, "merchelloCustomers_creditLimit", "Credit limit")}
                      .value=${this._creditLimit}
                      ?readonly=${this._isReadOnly}
                      ?disabled=${this._isReadOnly}
                      ?invalid=${Boolean(this._fieldErrors.creditLimit)}
                      @input=${(e: Event) => {
                        this._creditLimit = (e.target as HTMLInputElement).value;
                      }}>
                    </uui-input>
                    ${this._fieldErrors.creditLimit ? html`<div class="field-error" role="alert">${this._fieldErrors.creditLimit}</div>` : nothing}
                  </uui-form-layout-item>
                </div>
              `
            : nothing}
        </div>
      </uui-box>

      <!-- Privacy & Lifecycle -->
      ${this._canExport || this._canWrite || this._canErase
        ? html`
            <uui-box headline=${localizeTerm(this, "merchelloCustomers_privacyAndLifecycle", "Privacy & lifecycle")}>
              <p class="muted privacy-desc">
                ${localizeTerm(
                  this,
                  "merchelloCustomers_privacyAndLifecycleDescription",
                  "Manage GDPR data subject requests, deduplicate duplicate customer records, or erase personal data while keeping statutory financial totals intact.",
                )}
              </p>
              <div class="privacy-actions">
                ${this._canExport
                  ? html`
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCustomers_exportCustomerDataDsar", "Export customer data (DSAR)")}
                        @click=${this._handleExportDsar}>
                        <uui-icon name="icon-download-alt"></uui-icon>
                        ${localizeTerm(this, "merchelloCustomers_exportDataDsar", "Export data (DSAR)")}
                      </uui-button>
                    `
                  : nothing}
                ${this._canWrite && !this._isAnonymized
                  ? html`
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCustomers_mergeIntoAnotherCustomer", "Merge into another customer")}
                        @click=${this._handleMergeCustomer}>
                        <uui-icon name="icon-users"></uui-icon>
                        ${localizeTerm(this, "merchelloCustomers_mergeIntoAnotherCustomer", "Merge into another customer")}
                      </uui-button>
                    `
                  : nothing}
                ${this._canErase && !this._isAnonymized
                  ? html`
                      <uui-button
                        look="secondary"
                        color="danger"
                        label=${localizeTerm(this, "merchelloCustomers_anonymiseOrEraseLabel", "Anonymise or erase customer PII (GDPR)")}
                        @click=${this._handleEraseCustomer}>
                        <uui-icon name="icon-shield"></uui-icon>
                        ${localizeTerm(this, "merchelloCustomers_anonymiseErasePii", "Anonymise / Erase PII (GDPR)")}
                      </uui-button>
                    `
                  : nothing}
                ${this._canErase && !this._isAnonymized
                  ? html`
                      <uui-button
                        look="secondary"
                        color="danger"
                        label=${localizeTerm(this, "merchelloCustomers_permanentlyDeleteCustomer", "Permanently delete customer")}
                        ?disabled=${this._isDeleting || (c.orderCount ?? 0) > 0}
                        title=${(c.orderCount ?? 0) > 0
                          ? localizeTerm(
                              this,
                              "merchelloCustomers_cannotHardDeleteWithOrdersHint",
                              "Customers with order history cannot be permanently deleted. Use Anonymise / Erase PII (GDPR) above instead.",
                            )
                          : localizeTerm(this, "merchelloCustomers_permanentlyDeleteCustomer", "Permanently delete customer")}
                        @click=${this._handleDeleteCustomer}>
                        <uui-icon name="icon-trash"></uui-icon>
                        ${localizeTerm(this, "merchelloCustomers_deleteCustomer", "Delete customer")}
                      </uui-button>
                      ${(c.orderCount ?? 0) > 0
                        ? html`
                            <p class="muted privacy-delete-hint">
                              ${localizeTerm(
                                this,
                                "merchelloCustomers_cannotHardDeleteWithOrdersHint",
                                "Customers with order history cannot be permanently deleted. Use Anonymise / Erase PII (GDPR) above instead.",
                              )}
                            </p>
                          `
                        : nothing}
                    `
                  : nothing}
              </div>
            </uui-box>
          `
        : nothing}
    `;
  }

  private _renderOverviewTab(): unknown {
    return html`
      ${this._renderKpiStrip()}
      <div class="overview-grid">
        <div class="overview-main">
          ${this._renderOrdersCard()}
          ${this._renderAddressesCard()}
          ${this._renderNotesCard()}
        </div>
        <div class="overview-sidebar">
          ${this._renderProfileSidebar()}
        </div>
      </div>
    `;
  }

  private _renderCommerceTab(): unknown {
    const c = this._customer!;
    const currency = this._getEffectiveCurrency();

    return html`
      <!-- Saved Payment Methods -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_savedPaymentMethodsCount", "Saved payment methods (%0%)", c.savedPaymentMethods.length)}>
        ${c.savedPaymentMethods.length === 0
          ? html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noSavedPaymentMethods", "No vaulted payment methods on file for this customer.")}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_paymentMethod", "Payment method")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_provider", "Provider")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_expiry", "Expiry")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_lastUsed", "Last used")}</uui-table-head-cell>
                    ${this._canErase && !this._isAnonymized ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>` : nothing}
                  </uui-table-head>
                  ${c.savedPaymentMethods.map((pm) => html`
                    <uui-table-row>
                      <uui-table-cell>
                        <div class="pm-label">
                          <strong>${pm.displayLabel || this._formatPaymentMethodType(pm.methodTypeLabel)}</strong>
                          ${pm.billingName ? html`<span class="muted">${pm.billingName}</span>` : nothing}
                        </div>
                      </uui-table-cell>
                      <uui-table-cell>${this._formatProviderAlias(pm.providerAlias)}</uui-table-cell>
                      <uui-table-cell>
                        ${pm.expiryMonth && pm.expiryYear
                          ? `${String(pm.expiryMonth).padStart(2, "0")}/${pm.expiryYear}`
                          : "—"}
                      </uui-table-cell>
                      <uui-table-cell>
                        <div class="inline-badges">
                          ${pm.isDefault ? html`<uui-tag color="positive">${localizeTerm(this, "merchelloCommon_default", "Default")}</uui-tag>` : nothing}
                          ${pm.isVerified ? html`<uui-tag look="secondary">${localizeTerm(this, "merchelloCustomers_verified", "Verified")}</uui-tag>` : nothing}
                        </div>
                      </uui-table-cell>
                      <uui-table-cell>${pm.dateLastUsed ? formatShortDate(pm.dateLastUsed) : "—"}</uui-table-cell>
                      ${this._canErase && !this._isAnonymized
                        ? html`
                            <uui-table-cell class="actions-col">
                              <div class="actions-cell">
                                <uui-button
                                  compact
                                  look="secondary"
                                  color="danger"
                                  label=${localizeTerm(this, "merchelloCustomers_revoke", "Revoke")}
                                  ?disabled=${this._revokingPaymentMethodId === pm.id}
                                  @click=${() => void this._handleRevokePaymentMethod(pm)}>
                                  ${localizeTerm(this, "merchelloCustomers_revoke", "Revoke")}
                                </uui-button>
                              </div>
                            </uui-table-cell>
                          `
                        : nothing}
                    </uui-table-row>
                  `)}
                </uui-table>
              </div>
            `}
      </uui-box>

      <!-- Gift Cards & Store Credit -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_giftCardsAndStoreCredit", "Gift cards & store credit (%0%)", c.giftCards.length)}>
        <uui-button
          slot="header-actions"
          compact
          look="secondary"
          href=${getGiftCardsListHref({ customerId: c.id })}
          label=${localizeTerm(this, "merchelloCustomers_manageStoreCreditAndGiftCards", "View in Gift Cards")}>
          ${localizeTerm(this, "merchelloCustomers_manageStoreCreditAndGiftCards", "View in Gift Cards")}
        </uui-button>
        <div class="balance-pills">
          <div class="balance-pill">
            <span>${localizeTerm(this, "merchelloCustomers_storeCreditBalance", "Store credit")}</span>
            <strong class="numeric">${formatCurrency(c.totalStoreCreditBalance, currency)}</strong>
          </div>
          <div class="balance-pill">
            <span>${localizeTerm(this, "merchelloCustomers_giftCardBalance", "Gift card balance")}</span>
            <strong class="numeric">${formatCurrency(c.totalGiftCardBalance, currency)}</strong>
          </div>
        </div>
        ${c.giftCards.length === 0
          ? html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noGiftCards", "No gift cards or store credit associated with this customer.")}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_code", "Code")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_relationship", "Role")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCustomers_currentBalance", "Current balance")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCustomers_initialBalance", "Initial balance")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_expires", "Expires")}</uui-table-head-cell>
                  </uui-table-head>
                  ${c.giftCards.map((gc) => html`
                    <uui-table-row>
                      <uui-table-cell>
                        <a
                          class="entity-link"
                          href=${getGiftCardsListHref({ customerId: c.id, giftCardId: gc.id })}>
                          <code>${gc.maskedCode}</code>
                        </a>
                      </uui-table-cell>
                      <uui-table-cell>
                        <uui-tag look="secondary">${this._formatGiftCardType(gc.cardTypeLabel)}</uui-tag>
                      </uui-table-cell>
                      <uui-table-cell>${this._formatGiftCardRelationship(gc.relationship)}</uui-table-cell>
                      <uui-table-cell>
                        <merchello-status-badge cssClass=${gc.statusCssClass} label=${localizeStatusLabel(this, gc.statusLabel)}></merchello-status-badge>
                      </uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatCurrency(gc.currentBalance, gc.currencyCode)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatCurrency(gc.initialBalance, gc.currencyCode)}</uui-table-cell>
                      <uui-table-cell>${gc.expirationDate ? formatCalendarDay(gc.expirationDate) : "—"}</uui-table-cell>
                    </uui-table-row>
                  `)}
                </uui-table>
              </div>
            `}
      </uui-box>

      <!-- Subscriptions -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_subscriptionsCount", "Subscriptions (%0%)", c.subscriptions.length)}>
        ${c.subscriptions.length === 0
          ? html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noSubscriptions", "No subscriptions found for this customer.")}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_plan", "Plan")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCommon_amount", "Amount")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCommon_quantity", "Qty")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_nextBillingHeader", "Next billing")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_provider", "Provider")}</uui-table-head-cell>
                  </uui-table-head>
                  ${c.subscriptions.map((sub) => html`
                    <uui-table-row>
                      <uui-table-cell>
                        <a
                          class="entity-link"
                          href=${getSubscriptionsListHref("subscriptions", sub.id)}>
                          <strong>${sub.planName}</strong>
                        </a>
                      </uui-table-cell>
                      <uui-table-cell>
                        <merchello-status-badge cssClass=${sub.statusCssClass} label=${localizeStatusLabel(this, sub.statusLabel)}></merchello-status-badge>
                      </uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatCurrency(sub.amount, sub.currencyCode)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(sub.quantity, 0)}</uui-table-cell>
                      <uui-table-cell>${sub.nextBillingDate ? formatCalendarDay(sub.nextBillingDate) : "—"}</uui-table-cell>
                      <uui-table-cell>${this._formatProviderAlias(sub.paymentProviderAlias)}</uui-table-cell>
                    </uui-table-row>
                  `)}
                </uui-table>
              </div>
            `}
      </uui-box>

      <!-- Abandoned Checkouts -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_abandonedCheckoutsCount", "Abandoned checkouts (%0%)", c.abandonedCheckouts.length)}>
        ${c.abandonedCheckouts.length === 0
          ? html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noAbandonedCheckouts", "No abandoned checkouts recorded for this customer.")}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCustomers_basketTotal", "Basket total")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCustomers_itemsColumn", "Items")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCustomers_recoveryEmailsSent", "Recovery emails")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_lastActivity", "Last activity")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_recoveredOrder", "Recovered order")}</uui-table-head-cell>
                  </uui-table-head>
                  ${c.abandonedCheckouts.map((ab) => html`
                    <uui-table-row>
                      <uui-table-cell>
                        <merchello-status-badge cssClass=${ab.statusCssClass} label=${localizeStatusLabel(this, ab.statusLabel)}></merchello-status-badge>
                      </uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatCurrency(ab.basketTotal, ab.currencyCode || currency, ab.currencySymbol || undefined)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(ab.itemCount, 0)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(ab.recoveryEmailsSent, 0)}</uui-table-cell>
                      <uui-table-cell>${formatDateTime(ab.lastActivityUtc)}</uui-table-cell>
                      <uui-table-cell>
                        ${ab.recoveredInvoiceId
                          ? html`<a class="entity-link" href=${getOrderDetailHref(ab.recoveredInvoiceId)}>${localizeTerm(this, "merchelloCustomers_viewOrder", "View order")}</a>`
                          : "—"}
                      </uui-table-cell>
                    </uui-table-row>
                  `)}
                </uui-table>
              </div>
            `}
      </uui-box>
    `;
  }

  private _renderActivityTab(): unknown {
    const c = this._customer!;

    return html`
      <!-- Marketing Consent History -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_marketingConsentHistory", "Marketing consent history (%0%)", c.marketingConsentHistory.length)}>
        ${c.marketingConsentHistory.length === 0
          ? html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noMarketingConsentHistory", "No marketing consent changes recorded yet.")}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_date", "Date")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_marketingConsentSource", "Source")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_detailsTab", "Details")}</uui-table-head-cell>
                  </uui-table-head>
                  ${c.marketingConsentHistory.map((ev) => html`
                    <uui-table-row>
                      <uui-table-cell>${formatDateTime(ev.dateCreated)}</uui-table-cell>
                      <uui-table-cell>
                        <uui-tag color=${ev.newAcceptsMarketing ? "positive" : "default"}>
                          ${this._formatOptInLevel(ev.newOptInLevel, ev.newAcceptsMarketing)}
                        </uui-tag>
                      </uui-table-cell>
                      <uui-table-cell>${ev.consentSource ? formatMarketingConsentSource(this, ev.consentSource) : "—"}</uui-table-cell>
                      <uui-table-cell class="wrap-cell">${ev.actionDescription || "—"}</uui-table-cell>
                    </uui-table-row>
                  `)}
                </uui-table>
              </div>
            `}
      </uui-box>

      <!-- Email Delivery Log -->
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_emailDeliveryLog", "Email delivery log (%0%)", c.emailDeliveries.length)}>
        ${c.emailDeliveries.length === 0
          ? html`<p class="muted-empty">${localizeTerm(this, "merchelloCustomers_noEmailDeliveries", "No outbound email deliveries recorded for this customer.")}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_date", "Date")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_emailSubject", "Subject")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_emailTopic", "Topic")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_relatedEntity", "Related")}</uui-table-head-cell>
                  </uui-table-head>
                  ${c.emailDeliveries.map((d) => html`
                    <uui-table-row>
                      <uui-table-cell>${formatDateTime(d.dateSent || d.dateCreated)}</uui-table-cell>
                      <uui-table-cell class="wrap-cell">
                        <div><strong>${d.emailSubject || this._formatEmailTopic(d.topic)}</strong></div>
                        ${d.emailRecipients ? html`<div class="muted">${d.emailRecipients}</div>` : nothing}
                        ${d.errorMessage ? html`<div class="text-danger">${d.errorMessage}</div>` : nothing}
                      </uui-table-cell>
                      <uui-table-cell>${this._formatEmailTopic(d.topic)}</uui-table-cell>
                      <uui-table-cell>
                        <merchello-status-badge cssClass=${d.statusCssClass} label=${localizeStatusLabel(this, d.statusLabel)}></merchello-status-badge>
                      </uui-table-cell>
                      <uui-table-cell>
                        ${d.entityType === "Invoice" && d.entityId
                          ? html`<a class="entity-link" href=${getOrderDetailHref(d.entityId)}>${localizeTerm(this, "merchelloCustomers_viewOrder", "View order")}</a>`
                          : d.entityType === "Return" && d.entityId
                            ? html`<a class="entity-link" href=${getReturnDetailHref(d.entityId)}>${localizeTerm(this, "merchelloCustomers_viewReturn", "View return")}</a>`
                            : d.entityType === "DraftOrder" && d.entityId
                              ? html`<a class="entity-link" href=${getDraftOrdersListHref(d.entityId)}>${localizeTerm(this, "merchelloCustomers_viewDraftOrder", "View draft order")}</a>`
                              : this._formatEntityType(d.entityType)}
                      </uui-table-cell>
                    </uui-table-row>
                  `)}
                </uui-table>
              </div>
            `}
      </uui-box>
    `;
  }

  private _renderActiveTab(): unknown {
    if (this._activePath.includes("tab/commerce")) {
      return this._renderCommerceTab();
    }
    if (this._activePath.includes("tab/activity")) {
      return this._renderActivityTab();
    }
    return this._renderOverviewTab();
  }

  override render() {
    if (this._loadError && !this._customer) {
      return html`
        <umb-body-layout header-fit-height>
          <uui-button
            slot="header"
            compact
            href=${getCustomersListHref()}
            label=${localizeTerm(this, "merchelloCustomers_backToCustomers", "Back to customers")}
            class="back-button">
            <uui-icon name="icon-arrow-left"></uui-icon>
          </uui-button>
          <div class="error-state" role="alert">
            <uui-icon name="icon-alert"></uui-icon>
            <h3>${localizeTerm(this, "merchelloCustomers_unableToLoadCustomer", "Unable to load customer")}</h3>
            <p>${this._loadError}</p>
            <div class="error-actions">
              <uui-button look="secondary" href=${getCustomersListHref()} label=${localizeTerm(this, "merchelloCustomers_backToCustomers", "Back to customers")}>
                ${localizeTerm(this, "merchelloCustomers_backToCustomers", "Back to customers")}
              </uui-button>
              <uui-button look="primary" label=${localizeTerm(this, "merchelloCommon_retry", "Retry")} @click=${() => void this.#workspaceContext?.reloadCustomer()}>
                ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              </uui-button>
            </div>
          </div>
        </umb-body-layout>
      `;
    }

    if (!this._customer) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    const c = this._customer;
    const displayName = this._getDisplayName();
    const marketingMeta = getMarketingStatusMeta(this, c);
    const hasOverviewErrors = Object.keys(this._fieldErrors).length > 0;
    const commerceCount =
      c.savedPaymentMethods.length + c.giftCards.length + c.subscriptions.length + c.abandonedCheckouts.length;
    const activityCount = c.marketingConsentHistory.length + c.emailDeliveries.length;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <uui-button
          slot="header"
          compact
          href=${getCustomersListHref()}
          label=${localizeTerm(this, "merchelloCustomers_backToCustomers", "Back to customers")}
          class="back-button">
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <div id="header" slot="header">
          <umb-icon name="icon-user"></umb-icon>
          <div class="header-identity">
            <div class="header-name-row">
              <h1>${displayName}</h1>
              ${c.isAnonymized
                ? html`<span class="chip chip--warning">${localizeTerm(this, "merchelloCustomers_anonymisedBadge", "Anonymised")}</span>`
                : nothing}
              ${c.isFlagged
                ? html`<span class="chip chip--danger">${localizeTerm(this, "merchelloCustomers_flaggedBadge", "Flagged")}</span>`
                : nothing}
              <span class="marketing-badge marketing-badge--${marketingMeta.variant}">${marketingMeta.label}</span>
            </div>
            <div class="header-sub-row">
              <span>${c.email}</span>
              ${!c.isAnonymized
                ? html`
                    <uui-button
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCustomers_copyEmailAddress", "Copy email %0%", c.email)}
                      @click=${this._handleCopyEmail}>
                      <uui-icon name="icon-documents"></uui-icon>
                    </uui-button>
                  `
                : nothing}
              ${c.townCity || c.country || c.countryCode
                ? html`<span class="muted">· ${[c.townCity, c.country || c.countryCode].filter(Boolean).join(", ")}</span>`
                : nothing}
              <span class="muted">· ${c.memberKey ? localizeTerm(this, "merchelloCustomers_memberLinked", "Linked") : localizeTerm(this, "merchelloCustomers_memberGuest", "Guest")}</span>
            </div>
          </div>
          <div class="header-buttons">
            <uui-button
              compact
              look="secondary"
              ?disabled=${this._isLoading}
              label=${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
              @click=${() => void this._handleRefresh()}>
              <uui-icon name="icon-sync"></uui-icon>
              ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
            </uui-button>
          </div>
        </div>

        <umb-body-layout header-fit-height header-no-padding>
          <uui-tab-group slot="header">
            <uui-tab
              label=${localizeTerm(this, "merchelloCustomers_overviewTab", "Profile & orders")}
              href="${this._routerPath}/tab/overview"
              ?active=${this._activePath.includes("tab/overview") || this._activePath === ""}>
              ${localizeTerm(this, "merchelloCustomers_overviewTab", "Profile & orders")}
              ${hasOverviewErrors ? html`<uui-badge slot="extra" color="danger" attention>!</uui-badge>` : nothing}
            </uui-tab>
            <uui-tab
              label=${localizeTerm(this, "merchelloCustomers_commerceTab", "Billing & commerce")}
              href="${this._routerPath}/tab/commerce"
              ?active=${this._activePath.includes("tab/commerce")}>
              ${localizeTerm(this, "merchelloCustomers_commerceTab", "Billing & commerce")}
              ${commerceCount > 0 ? html`<uui-badge slot="extra" color="default">${commerceCount}</uui-badge>` : nothing}
            </uui-tab>
            <uui-tab
              label=${localizeTerm(this, "merchelloCustomers_activityTab", "Emails & consent")}
              href="${this._routerPath}/tab/activity"
              ?active=${this._activePath.includes("tab/activity")}>
              ${localizeTerm(this, "merchelloCustomers_activityTab", "Emails & consent")}
              ${activityCount > 0 ? html`<uui-badge slot="extra" color="default">${activityCount}</uui-badge>` : nothing}
            </uui-tab>
          </uui-tab-group>

          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          <div class="tab-content">
            ${c.isAnonymized
              ? html`
                  <div class="anonymized-banner" role="status">
                    <uui-icon name="icon-shield"></uui-icon>
                    <div>
                      <strong>${localizeTerm(this, "merchelloCustomers_anonymisedReadOnlyTitle", "Customer PII anonymised (read-only)")}</strong>
                      <p>
                        ${c.dateAnonymizedUtc
                          ? localizeTerm(this, "merchelloCustomers_anonymisedReadOnlyWithDate", "This customer was anonymised on %0%. Profile edits, merges, and further erasure are permanently disabled.", formatDateTime(c.dateAnonymizedUtc))
                          : localizeTerm(this, "merchelloCustomers_anonymisedReadOnlyWithoutDate", "This customer was anonymised. Profile edits, merges, and further erasure are permanently disabled.")}
                      </p>
                    </div>
                  </div>
                `
              : nothing}

            ${this._renderActiveTab()}
          </div>
        </umb-body-layout>

        ${!this._isReadOnly
          ? html`
              <umb-footer-layout slot="footer">
                ${this._isDirty()
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_discard", "Discard")}
                        ?disabled=${this._isSaving}
                        @click=${this._handleDiscardChanges}>
                        ${localizeTerm(this, "merchelloCommon_discard", "Discard")}
                      </uui-button>
                    `
                  : nothing}
                <uui-button
                  slot="actions"
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")}
                  ?disabled=${this._isSaving || !this._isDirty()}
                  @click=${this._handleSave}>
                  ${this._isSaving
                    ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                    : localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")}
                </uui-button>
              </umb-footer-layout>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    tabBadgeStyles,
    css`
      :host {
        display: block;
        height: 100%;
        --uui-tab-background: var(--uui-color-surface);
      }

      .loading {
        display: flex;
        justify-content: center;
        align-items: center;
        height: 100%;
      }

      .inline-loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-5);
      }

      .error-state {
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        text-align: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-layout-3);
      }

      .error-state uui-icon {
        font-size: 2rem;
        color: var(--uui-color-danger);
      }

      .error-actions {
        display: flex;
        gap: var(--uui-size-space-2);
      }

      .back-button {
        margin-inline-end: var(--uui-size-space-2);
      }

      #header {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex: 1;
        min-width: 0;
        padding: var(--uui-size-space-3) 0;
      }

      #header umb-icon {
        font-size: 24px;
        color: var(--uui-color-text-alt);
        flex-shrink: 0;
      }

      .header-identity {
        display: flex;
        flex-direction: column;
        gap: 4px;
        flex: 1;
        min-width: 0;
      }

      .header-name-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .header-name-row h1 {
        margin: 0;
        font-size: var(--uui-type-h5-size);
        font-weight: 700;
        line-height: 1.2;
      }

      .header-sub-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text);
      }

      .header-buttons {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-shrink: 0;
      }

      uui-tab-group {
        --uui-tab-divider: var(--uui-color-border);
        width: 100%;
      }

      uui-tab {
        overflow: visible;
      }

      umb-router-slot {
        display: none;
      }

      .tab-content {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-5);
        padding: var(--uui-size-layout-1);
      }

      .kpi-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(190px, 1fr));
        gap: var(--uui-size-space-4);
      }

      .kpi-card {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .kpi-label {
        font-size: 0.75rem;
        font-weight: 600;
        text-transform: uppercase;
        letter-spacing: 0.04em;
        color: var(--uui-color-text-alt);
      }

      .kpi-value {
        font-size: 1.5rem;
        font-weight: 700;
        color: var(--uui-color-text);
      }

      .kpi-value--danger {
        color: var(--uui-color-danger);
      }

      .kpi-sub {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .numeric {
        font-variant-numeric: tabular-nums;
      }

      .overview-grid {
        display: grid;
        grid-template-columns: minmax(0, 1.6fr) minmax(320px, 1fr);
        gap: var(--uui-size-space-5);
        align-items: start;
      }

      @media (max-width: 1080px) {
        .overview-grid {
          grid-template-columns: 1fr;
        }
      }

      .overview-main,
      .overview-sidebar {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-5);
        min-width: 0;
      }

      .sidebar-form {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .sidebar-form uui-input,
      .sidebar-form uui-select,
      .sidebar-form uui-textarea {
        width: 100%;
      }

      .sidebar-subsection {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .subsection-label {
        font-size: var(--uui-type-small-size);
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .sidebar-divider {
        height: 1px;
        background: var(--uui-color-divider);
      }

      .form-grid-2 {
        display: grid;
        grid-template-columns: repeat(2, minmax(0, 1fr));
        gap: var(--uui-size-space-3);
      }

      @media (max-width: 640px) {
        .form-grid-2 {
          grid-template-columns: 1fr;
        }
      }

      .toggle-row {
        display: flex;
        align-items: flex-start;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding-top: var(--uui-size-space-2);
        border-top: 1px solid var(--uui-color-divider);
      }

      .toggle-row:first-child {
        padding-top: 0;
        border-top: none;
      }

      .muted {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .muted-empty {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .text-danger {
        color: var(--uui-color-danger);
        font-size: var(--uui-type-small-size);
      }

      .field-error {
        color: var(--uui-color-danger);
        font-size: var(--uui-type-small-size);
        margin-top: 4px;
      }

      .member-meta {
        margin-top: var(--uui-size-space-1);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .chip {
        display: inline-flex;
        align-items: center;
        padding: 2px 8px;
        border-radius: 12px;
        font-size: 0.75rem;
        font-weight: 600;
      }

      .chip--warning {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .chip--danger {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .chip--info {
        background: color-mix(in srgb, var(--uui-color-interactive) 14%, var(--uui-color-surface));
        color: var(--uui-color-interactive);
        border: 1px solid color-mix(in srgb, var(--uui-color-interactive) 35%, transparent);
      }

      .chip--neutral {
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        border: 1px solid var(--uui-color-border);
      }

      .marketing-badge {
        display: inline-block;
        padding: 2px 8px;
        border-radius: 12px;
        font-size: 0.75rem;
        font-weight: 600;
      }

      .marketing-badge--confirmed {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .marketing-badge--single {
        background: color-mix(in srgb, var(--uui-color-positive) 16%, var(--uui-color-surface));
        color: var(--uui-color-positive-emphasis, var(--uui-color-positive));
        border: 1px solid color-mix(in srgb, var(--uui-color-positive) 35%, transparent);
      }

      .marketing-badge--pending {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .marketing-badge--unsubscribed {
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text-alt);
        border: 1px solid var(--uui-color-border);
      }

      .marketing-meta {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .pending-actions {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .tag-chips,
      .segment-chips,
      .inline-badges {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .segment-chip {
        display: inline-flex;
        align-items: center;
        padding: 4px 10px;
        border-radius: 999px;
        font-size: 0.75rem;
        font-weight: 600;
        text-decoration: none;
        border: 1px solid transparent;
      }

      .segment-chip--automated {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .segment-chip--manual {
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        border-color: var(--uui-color-border);
      }

      .segment-chip:hover {
        text-decoration: underline;
      }

      .segment-chip:focus-visible,
      .entity-link:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
        border-radius: var(--uui-border-radius);
      }

      .actions-cell {
        display: flex;
        justify-content: flex-end;
        gap: var(--uui-size-space-1);
      }

      .account-banner {
        display: flex;
        align-items: center;
        justify-content: space-between;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .account-banner__info {
        display: flex;
        flex-direction: column;
        gap: 2px;
        font-size: var(--uui-type-small-size);
      }

      .account-banner__actions {
        display: flex;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .pagination-wrap {
        margin-top: var(--uui-size-space-3);
      }

      .address-grid {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(260px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .address-card {
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .address-card-header {
        display: flex;
        align-items: flex-start;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .address-card-title {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        flex-wrap: wrap;
      }

      .address-card-actions {
        display: flex;
        gap: var(--uui-size-space-1);
      }

      .address-lines {
        font-size: var(--uui-type-small-size);
        line-height: 1.45;
      }

      .privacy-desc {
        margin: 0 0 var(--uui-size-space-3);
      }

      .privacy-actions {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .privacy-actions uui-button {
        width: 100%;
      }

      .privacy-delete-hint {
        margin: 0;
        font-size: var(--uui-type-small-size);
        line-height: 1.4;
      }

      .balance-pills {
        display: flex;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
        margin-bottom: var(--uui-size-space-4);
      }

      .balance-pill {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }

      .pm-label {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .entity-link {
        color: var(--uui-color-interactive);
        text-decoration: none;
        font-weight: 500;
      }

      .entity-link:hover {
        text-decoration: underline;
      }

      .wrap-cell {
        white-space: normal;
        max-width: 380px;
      }

      .anonymized-banner {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
        border-radius: var(--uui-border-radius);
      }

      .anonymized-banner p {
        margin: 4px 0 0;
        font-size: var(--uui-type-small-size);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .error-banner span {
        flex: 1;
      }

      code {
        font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
        font-size: 0.8125rem;
      }
    `,
  ];
}

export default MerchelloCustomerDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-detail": MerchelloCustomerDetailElement;
  }
}
