function getApi() {
    return window.MerchelloApi;
}

const SAFE_COLOR_REGEX = /^(?:#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})|rgba?\(\s*\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|hsla?\(\s*\d{1,3}(?:deg|rad|grad|turn)?(?:\s*,\s*|\s+)\d{1,3}%(?:\s*,\s*|\s+)\d{1,3}%(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|transparent|[a-zA-Z]{3,24})$/;
const ALLOWED_BORDER_STYLES = new Set(["none", "solid", "dashed", "dotted", "double"]);
const DECIMAL_NUMBER_REGEX = /^[+-]?(?:\d+(?:\.\d+)?|\.\d+)$/;
const ISO_DATE_REGEX = /^(\d{4})-(\d{2})-(\d{2})$/;
const DEFAULT_ALLOWED_UPLOAD_EXTENSIONS = [".png", ".jpg", ".jpeg", ".webp", ".pdf", ".txt"];
const IMAGE_UPLOAD_EXTENSIONS = new Set([".png", ".jpg", ".jpeg", ".webp"]);
const DEFAULT_MAX_UPLOAD_BYTES = 5 * 1024 * 1024;
const HARD_MAX_UPLOAD_BYTES = 25 * 1024 * 1024;

function isValidIsoDateString(value) {
    const match = ISO_DATE_REGEX.exec(value);
    if (!match) return false;
    const year = Number.parseInt(match[1], 10);
    const month = Number.parseInt(match[2], 10);
    const day = Number.parseInt(match[3], 10);
    if (month < 1 || month > 12 || day < 1 || day > 31) return false;
    const dt = new Date(Date.UTC(year, month - 1, day));
    return dt.getUTCFullYear() === year && dt.getUTCMonth() === month - 1 && dt.getUTCDate() === day;
}

function formatUploadBytes(bytes) {
    if (!Number.isFinite(bytes) || bytes < 0) return "";
    if (bytes >= 1024 * 1024) {
        const mb = bytes / (1024 * 1024);
        const formattedMb = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 }).format(mb);
        return `${formattedMb} MB`;
    }
    if (bytes >= 1024) {
        return `${Math.round(bytes / 1024)} KB`;
    }
    return `${bytes} B`;
}

function buildSanitizedUpsellStyle(surfaceStyle, elementKey) {
    const elStyle = surfaceStyle?.[elementKey];
    if (!elStyle || typeof elStyle !== "object") return "";
    const parts = [];
    if (typeof elStyle.textColor === "string" && SAFE_COLOR_REGEX.test(elStyle.textColor.trim())) {
        parts.push(`color: ${elStyle.textColor.trim()}`);
    }
    if (typeof elStyle.backgroundColor === "string" && SAFE_COLOR_REGEX.test(elStyle.backgroundColor.trim())) {
        parts.push(`background-color: ${elStyle.backgroundColor.trim()}`);
    }
    if (typeof elStyle.borderColor === "string" && SAFE_COLOR_REGEX.test(elStyle.borderColor.trim())) {
        parts.push(`border-color: ${elStyle.borderColor.trim()}`);
    }
    if (typeof elStyle.borderStyle === "string" && ALLOWED_BORDER_STYLES.has(elStyle.borderStyle.trim().toLowerCase())) {
        parts.push(`border-style: ${elStyle.borderStyle.trim().toLowerCase()}`);
    } else if (elStyle.borderColor || Number.isFinite(Number(elStyle.borderWidth))) {
        parts.push("border-style: solid");
    }
    if (elStyle.borderWidth != null && Number.isFinite(Number(elStyle.borderWidth))) {
        const width = Math.min(12, Math.max(0, Math.round(Number(elStyle.borderWidth))));
        parts.push(`border-width: ${width}px`);
    }
    if (elStyle.borderRadius != null && Number.isFinite(Number(elStyle.borderRadius))) {
        const radius = Math.min(64, Math.max(0, Math.round(Number(elStyle.borderRadius))));
        parts.push(`border-radius: ${radius}px`);
    }
    return parts.join("; ");
}

function isSafeProductUrl(url) {
    if (typeof url !== "string") return false;
    const trimmed = url.trim();
    if (!trimmed) return false;
    if (trimmed.startsWith("/") && !trimmed.startsWith("//")) return true;
    try {
        const parsed = new URL(trimmed, window.location.origin);
        return parsed.protocol === "https:" || parsed.protocol === "http:";
    } catch {
        return false;
    }
}

function parseOptionKeySet(variantOptionsKey) {
    if (!variantOptionsKey || typeof variantOptionsKey !== "string") {
        return new Set();
    }
    return new Set(
        variantOptionsKey
            .split(",")
            .map((id) => id.trim().toLowerCase())
            .filter((id) => id.length > 0)
    );
}

function readJsonScript(id, fallback) {
    const el = document.getElementById(id);
    if (!el) return fallback;
    try {
        const parsed = JSON.parse(el.textContent || "");
        return parsed && typeof parsed === "object" ? parsed : fallback;
    } catch {
        return fallback;
    }
}

export function registerProductPage(Alpine) {
    Alpine.data("productPage", (configArg) => {
        const config = configArg && typeof configArg === "object" ? configArg : readJsonScript("product-page-config", {});
        return {
        selectedVariantId: config.selectedVariantId,
        selectedOptions: config.selectedOptions || {},
        selectedAddons: [],
        customProperties: {},
        uploadedFiles: {},
        uploadingFileOptions: {},
        addonValidationErrors: {},
        quantity: 1,
        isLoading: false,
        productId: config.productId || null,
        upsellSuggestions: [],
        upsellsLoading: false,
        trackedUpsellKeys: new Set(),
        upsellRequestId: 0,
        activeSlideIndex: 0,
        localizedStrings: {
            preOrder: config.localizedStrings?.preOrder || "Pre-Order",
            availableOnBackorder: config.localizedStrings?.availableOnBackorder || "Available on Backorder",
            preOrderCta: config.localizedStrings?.preOrderCta || "Pre-Order",
            backorderCta: config.localizedStrings?.backorderCta || "Backorder",
            addToCart: config.localizedStrings?.addToCart || "Add to Basket",
            inStock: config.localizedStrings?.inStock || "In Stock",
            outOfStock: config.localizedStrings?.outOfStock || "Out of Stock",
            doesNotShipToCountry: config.localizedStrings?.doesNotShipToCountry || "Not available in your location",
            backInStockInvalidEmail: config.localizedStrings?.backInStockInvalidEmail || "Please enter a valid email address.",
            backInStockSuccess: config.localizedStrings?.backInStockSuccess || "You're on the list! We'll email you as soon as this item is back in stock.",
            backInStockAlreadySubscribed: config.localizedStrings?.backInStockAlreadySubscribed || "You're already on the waitlist — we'll email you as soon as this item is back in stock.",
            backInStockError: config.localizedStrings?.backInStockError || "Unable to subscribe right now. Please try again.",
            subscribeAndSave: config.localizedStrings?.subscribeAndSave || "Subscribe & Save",
            startFreeTrial: config.localizedStrings?.startFreeTrial || "Start Free Trial",
            saveUpToPercent: config.localizedStrings?.saveUpToPercent || "Save up to {0}%",
            savePercent: config.localizedStrings?.savePercent || "Save {0}%",
            trialOptionSummary: config.localizedStrings?.trialOptionSummary || "{0} today ({1}-day trial, then {2})",
            trialHeroSummary: config.localizedStrings?.trialHeroSummary || "{0}-day free trial, then {1}",
            dueTodayFormat: config.localizedStrings?.dueTodayFormat || "{0} due today",
            thenRecurring: config.localizedStrings?.thenRecurring || "then {0}",
            freeTrialDays: config.localizedStrings?.freeTrialDays || "{0}-day free trial"
        },
        backInStockEnabled: config.backInStockEnabled !== false,
        culture: config.culture || "",
        backInStockEmail: config.signedInEmail || "",
        backInStockTrap: "",
        backInStockSubmitting: false,
        backInStockSuccess: "",
        backInStockError: "",
        statusAnnouncement: "",

        mainSwiper: null,
        thumbsSwiper: null,

        variants: config.variants || [],
        variantOptions: config.variantOptions || [],
        addonOptions: config.addonOptions || [],
        productUrl: config.productUrl,
        currencyCode: config.currencyCode || "",
        currencySymbol: config.currencySymbol || "",
        decimalPlaces: typeof config.decimalPlaces === "number" ? config.decimalPlaces : null,
        lowStockThreshold: config.lowStockThreshold ?? 5,
        maxLineItemQuantity: config.maxLineItemQuantity ?? 10000,
        defaultIncludesTax: config.includesTax || false,
        defaultTaxRate: config.taxRate || 0,
        incTaxRateTemplate: config.incTaxRateTemplate || "inc. {0}% tax",
        googleAutoDiscount: config.googleAutoDiscount || null,
        sellingPlansConfig: config.sellingPlans || { allowOneTimePurchase: true, requiresSellingPlan: false, groups: [] },
        purchaseMode: config.sellingPlans?.requiresSellingPlan ? "subscribe" : "one-time",
        selectedSellingPlanId: (config.sellingPlans?.groups || []).flatMap((g) => g.plans || [])[0]?.id || "",
        _pageHideHandler: null,

        get allSellingPlans() {
            return (this.sellingPlansConfig?.groups || []).flatMap((g) => g.plans || []);
        },

        get hasSellingPlans() {
            return this.allSellingPlans.length > 0;
        },

        get activeSellingPlan() {
            if (!this.hasSellingPlans || this.purchaseMode !== "subscribe") return null;
            return this.allSellingPlans.find((p) => p.id === this.selectedSellingPlanId) || this.allSellingPlans[0] || null;
        },

        get activeSellingPlanPrice() {
            const plan = this.activeSellingPlan;
            if (!plan) return null;
            const prices = this.currentVariant?.sellingPlanPrices || [];
            return prices.find((sp) => sp.sellingPlanId === plan.id) || null;
        },

        get maxSellingPlanSavingsPct() {
            const prices = this.currentVariant?.sellingPlanPrices || [];
            return prices.reduce((max, sp) => Math.max(max, Number(sp.savingsPercentage) || 0), 0);
        },

        get formattedSelectedSellingPlanPrice() {
            const prices = this.currentVariant?.sellingPlanPrices || [];
            const targetId = this.selectedSellingPlanId || this.allSellingPlans[0]?.id;
            const match = prices.find((sp) => sp.sellingPlanId === targetId) || prices[0];
            if (!match) return this.formattedDisplayPrice;
            return match.isZeroUpfrontTrial ? match.formattedUpfrontUnitPrice : match.formattedRecurringUnitPrice;
        },

        get formattedSaveUpToBadge() {
            const template = this.localizedStrings.saveUpToPercent || "Save up to {0}%";
            return template.replace("{0}", String(this.maxSellingPlanSavingsPct));
        },

        get isZeroUpfrontTrialActive() {
            return Boolean(this.purchaseMode === "subscribe" && this.activeSellingPlanPrice?.isZeroUpfrontTrial);
        },

        get hasSellingPlanDiscount() {
            return Boolean(
                this.purchaseMode === "subscribe" &&
                this.activeSellingPlanPrice &&
                Number(this.activeSellingPlanPrice.savingsPercentage) > 0
            );
        },

        get formattedActiveSellingPlanSavings() {
            const pct = Number(this.activeSellingPlanPrice?.savingsPercentage) || 0;
            if (pct <= 0) return "";
            const template = this.localizedStrings.savePercent || "Save {0}%";
            return template.replace("{0}", String(pct));
        },

        get formattedSubscriptionComparePrice() {
            return this.formatCurrencyAmount(this.displayPrice + this.addonsDisplayTotal);
        },

        get formattedDueTodayLabel() {
            const amount = this.addonsDisplayTotal !== 0
                ? this.formatCurrencyAmount(this.displayTotalPrice)
                : (this.activeSellingPlanPrice?.formattedUpfrontUnitPrice || this.formatCurrencyAmount(0));
            const template = this.localizedStrings.dueTodayFormat || "{0} due today";
            return template.replace("{0}", amount);
        },

        get formattedDueTodayLineTotalLabel() {
            const qty = Math.max(1, Number.parseInt(this.quantity, 10) || 1);
            const amount = this.formatCurrencyAmount(this.displayTotalPrice * qty);
            const template = this.localizedStrings.dueTodayFormat || "{0} due today";
            return template.replace("{0}", amount);
        },

        get formattedZeroUpfrontRecurringLabel() {
            if (!this.activeSellingPlanPrice) return "";
            const recurring = this.addonsDisplayTotal !== 0
                ? this.formatCurrencyAmount((Number(this.activeSellingPlanPrice.recurringUnitPrice) || 0) + this.addonsDisplayTotal)
                : (this.activeSellingPlanPrice.formattedRecurringUnitPrice || "");
            if (!recurring) return "";
            const thenTpl = this.localizedStrings.thenRecurring || "then {0}";
            const cadence = this.activeSellingPlanCadenceLabel;
            return `${thenTpl.replace("{0}", recurring)}${cadence ? ` ${cadence}` : ""}`;
        },

        get formattedZeroUpfrontRecurringLineTotalLabel() {
            if (!this.activeSellingPlanPrice) return "";
            const qty = Math.max(1, Number.parseInt(this.quantity, 10) || 1);
            const recurringUnit = (Number(this.activeSellingPlanPrice.recurringUnitPrice) || 0) + this.addonsDisplayTotal;
            const recurringTotal = this.formatCurrencyAmount(recurringUnit * qty);
            const thenTpl = this.localizedStrings.thenRecurring || "then {0}";
            const cadence = this.activeSellingPlanCadenceLabel;
            return `${thenTpl.replace("{0}", recurringTotal)}${cadence ? ` ${cadence}` : ""}`;
        },

        get formattedTrialHeroSummary() {
            if (!this.activeSellingPlan || !this.activeSellingPlanPrice) return "";
            const template = this.localizedStrings.trialHeroSummary || "{0}-day free trial, then {1}";
            return template
                .replace("{0}", String(this.activeSellingPlan.trialDays || 0))
                .replace("{1}", this.activeSellingPlanPrice.formattedRecurringUnitPrice || "");
        },

        get activeSellingPlanCadenceLabel() {
            const plan = this.activeSellingPlan;
            if (!plan) return "";
            const interval = String(plan.billingInterval || "Monthly").toLowerCase();
            const count = Math.max(1, Number(plan.billingIntervalCount) || 1);
            if (interval === "daily" || interval === "1") return count === 1 ? "/ day" : `/ ${count} days`;
            if (interval === "weekly" || interval === "7") return count === 1 ? "/ week" : `/ ${count} weeks`;
            if (interval === "yearly" || interval === "365") return count === 1 ? "/ year" : `/ ${count} years`;
            return count === 1 ? "/ month" : `/ ${count} months`;
        },

        get activeSellingPlanTrialBadgeLabel() {
            const plan = this.activeSellingPlan;
            if (!plan || !plan.trialDays) return "";
            const template = this.localizedStrings.freeTrialDays || "{0}-day free trial";
            return template.replace("{0}", String(plan.trialDays));
        },

        formatSellingPlanOptionLabel(plan) {
            if (!plan) return "";
            const prices = this.currentVariant?.sellingPlanPrices || [];
            const priceInfo = prices.find((sp) => sp.sellingPlanId === plan.id);
            const parts = [plan.name];
            if (priceInfo) {
                if (priceInfo.isZeroUpfrontTrial && plan.trialDays > 0) {
                    const upfront = priceInfo.formattedUpfrontUnitPrice || this.formatCurrencyAmount(0);
                    const template = this.localizedStrings.trialOptionSummary || "{0} today ({1}-day trial, then {2})";
                    parts.push(
                        template
                            .replace("{0}", upfront)
                            .replace("{1}", String(plan.trialDays))
                            .replace("{2}", priceInfo.formattedRecurringUnitPrice || "")
                    );
                } else if (priceInfo.savingsPercentage > 0 && !String(plan.name || "").includes("%")) {
                    const saveTpl = this.localizedStrings.savePercent || "Save {0}%";
                    parts.push(`${priceInfo.formattedRecurringUnitPrice} (${saveTpl.replace("{0}", String(priceInfo.savingsPercentage))})`);
                } else {
                    parts.push(priceInfo.formattedRecurringUnitPrice);
                }
            }
            return parts.join(" — ");
        },

        get includesTax() {
            if (typeof this.currentVariant?.includesTax === "boolean") {
                return this.currentVariant.includesTax;
            }
            return this.defaultIncludesTax;
        },

        get effectiveTaxRate() {
            if (typeof this.currentVariant?.taxRate === "number") {
                return this.currentVariant.taxRate;
            }
            return this.defaultTaxRate;
        },

        get formattedTaxNote() {
            if (!this.includesTax || this.effectiveTaxRate <= 0) return "";
            const rateStr = new Intl.NumberFormat(this.culture || undefined, {
                maximumFractionDigits: 2
            }).format(this.effectiveTaxRate);
            return this.incTaxRateTemplate.replace("{0}", rateStr);
        },

        get hasGoogleAutoDiscount() {
            if (!this.googleAutoDiscount || !this.selectedVariantId) return false;
            const offerId = String(this.googleAutoDiscount.offerId || "").trim().toLowerCase();
            if (!offerId || offerId !== String(this.selectedVariantId).trim().toLowerCase()) {
                return false;
            }
            const pageExpiry = new Date(this.googleAutoDiscount.pageExpiryUtc);
            return !Number.isNaN(pageExpiry.getTime()) && pageExpiry > new Date() && this.googleUnitPrice < this.shopUnitPrice;
        },

        get shopUnitPrice() {
            return this.activePriceTier ? this.activePriceTier.unitPrice : this.displayPrice;
        },

        // The price Google signed, or the shop's own price when that is lower. The basket uses the same rule.
        get googleUnitPrice() {
            const signedPrice = Number(this.googleAutoDiscount?.signedPrice) || 0;
            if (signedPrice > 0) return Math.min(signedPrice, this.shopUnitPrice);
            const percentage = Number(this.googleAutoDiscount?.discountPercentage) || 0;
            return this.shopUnitPrice * (1 - percentage / 100);
        },

        get googleAutoDiscountLabel() {
            if (!this.hasGoogleAutoDiscount) return "";
            return `${Math.max(1, Math.round((1 - this.googleUnitPrice / this.shopUnitPrice) * 100))}% off`;
        },

        get formattedOriginalPrice() {
            return this.currentVariant?.formattedDisplayPrice || "";
        },

        get currentVariant() {
            return this.variants.find((variant) => variant.id === this.selectedVariantId) || this.variants[0];
        },

        get price() {
            return this.currentVariant?.price || 0;
        },

        get previousPrice() {
            return this.currentVariant?.previousPrice;
        },

        get displayPrice() {
            return this.currentVariant?.displayPrice || 0;
        },

        get displayPreviousPrice() {
            return this.currentVariant?.displayPreviousPrice;
        },

        get formattedDisplayPrice() {
            return this.currentVariant?.formattedDisplayPrice || "";
        },

        get formattedDisplayPreviousPrice() {
            return this.currentVariant?.formattedDisplayPreviousPrice;
        },

        get onSale() {
            return this.currentVariant?.onSale || false;
        },

        get isBundle() {
            return this.currentVariant?.isBundle || false;
        },

        get bundleComponents() {
            return this.currentVariant?.bundleComponents || [];
        },

        get priceTiers() {
            return this.currentVariant?.priceTiers || [];
        },

        get activePriceTier() {
            const tiers = this.priceTiers;
            if (!tiers || tiers.length === 0) return null;
            const qty = Math.max(1, Number.parseInt(this.quantity, 10) || 1);
            let matched = null;
            for (const tier of tiers) {
                if (tier.minQuantity <= qty) {
                    matched = tier;
                }
            }
            return matched || tiers[0];
        },

        get inStock() {
            return (this.currentVariant?.availableForPurchase || false) && this.canShipToLocation;
        },

        get trackStock() {
            return this.currentVariant?.trackStock || false;
        },

        // null when the store does not show its stock levels
        get stockCount() {
            return this.currentVariant?.totalStock ?? null;
        },

        exceedsStock(quantity) {
            return this.trackStock && !this.allowBackorder && this.stockCount !== null && quantity > this.stockCount;
        },

        get showStockLevels() {
            return this.currentVariant?.showStockLevels || false;
        },

        get canShipToLocation() {
            return this.currentVariant?.canShipToLocation ?? true;
        },

        get isBackorder() {
            return this.currentVariant?.isBackorder || false;
        },

        get allowBackorder() {
            return Boolean(this.currentVariant?.allowBackorder || this.currentVariant?.isBackorder);
        },

        get maxOrderableQuantity() {
            const raw = this.currentVariant?.maxOrderableQuantity;
            if (raw === null || raw === undefined) return null;
            const parsed = Number(raw);
            return Number.isFinite(parsed) ? Math.max(0, Math.floor(parsed)) : null;
        },

        get isEffectiveBackorder() {
            if (this.isBackorder) return true;
            const qty = Math.max(1, Number.parseInt(this.quantity, 10) || 1);
            return this.trackStock && this.allowBackorder && this.stockCount !== null && qty > this.stockCount;
        },

        get isPreOrder() {
            return this.currentVariant?.isPreOrder || false;
        },

        get expectedReleaseDateUtc() {
            return this.currentVariant?.expectedReleaseDateUtc || null;
        },

        get availabilityMessage() {
            return this.currentVariant?.availabilityMessage || "";
        },

        get addToCartCtaLabel() {
            if (this.purchaseMode === "subscribe" && this.activeSellingPlanPrice) {
                if (this.activeSellingPlanPrice.isZeroUpfrontTrial) {
                    return this.localizedStrings.startFreeTrial || "Start Free Trial";
                }
                return this.localizedStrings.subscribeAndSave || "Subscribe & Save";
            }
            if (this.isPreOrder) return this.localizedStrings.preOrderCta;
            if (this.isEffectiveBackorder) return this.localizedStrings.backorderCta;
            return this.localizedStrings.addToCart;
        },

        get images() {
            const variantImages = this.currentVariant?.images || [];
            const selectedSwatchImage = this.getSelectedSwatchImage();
            if (!selectedSwatchImage) return variantImages;

            return [
                selectedSwatchImage,
                ...variantImages.filter((image) => image !== selectedSwatchImage)
            ];
        },

        get sku() {
            return this.currentVariant?.sku || "";
        },

        get totalPrice() {
            const base = this.price;
            const addonsTotal = this.selectedAddons.reduce((sum, addon) => sum + addon.price, 0);
            return base + addonsTotal;
        },

        get addonsDisplayTotal() {
            return this.selectedAddons.reduce((sum, addon) => sum + (addon.displayPrice || 0), 0);
        },

        get displayTotalPrice() {
            if (this.purchaseMode === "subscribe" && this.activeSellingPlanPrice) {
                const subBase = this.activeSellingPlanPrice.isZeroUpfrontTrial
                    ? this.activeSellingPlanPrice.upfrontUnitPrice
                    : this.activeSellingPlanPrice.recurringUnitPrice;
                return subBase + this.addonsDisplayTotal;
            }
            const base = this.hasGoogleAutoDiscount ? this.googleUnitPrice : this.shopUnitPrice;
            return base + this.addonsDisplayTotal;
        },

        formatCurrencyAmount(amount) {
            if (this.currencySymbol && typeof this.decimalPlaces === "number") {
                const numeric = Number(amount);
                const safeValue = Number.isFinite(numeric) ? numeric : 0;
                const isNegative = safeValue < 0;
                const formattedNumber = new Intl.NumberFormat(undefined, {
                    minimumFractionDigits: this.decimalPlaces,
                    maximumFractionDigits: this.decimalPlaces
                }).format(Math.abs(safeValue));
                return `${isNegative ? "-" : ""}${this.currencySymbol}${formattedNumber}`;
            }
            return Alpine.store("currency").formatDisplayPrice(amount);
        },

        get formattedDisplayTotalPrice() {
            return this.formatCurrencyAmount(this.displayTotalPrice);
        },

        get hasVolumeDiscount() {
            return Boolean(
                this.purchaseMode !== "subscribe" &&
                this.activePriceTier &&
                this.activePriceTier.savingsPercentage > 0 &&
                !this.hasGoogleAutoDiscount
            );
        },

        get formattedBaseUnitPrice() {
            const baseUnit = this.priceTiers.length > 0 ? this.priceTiers[0].unitPrice : this.displayPrice;
            return this.formatCurrencyAmount(baseUnit + this.addonsDisplayTotal);
        },

        get formattedLineTotal() {
            const qty = Math.max(1, Number.parseInt(this.quantity, 10) || 1);
            return this.formatCurrencyAmount(this.displayTotalPrice * qty);
        },

        formatTierRange(tier) {
            if (!tier) return "";
            if (tier.maxQuantity != null) {
                return tier.minQuantity === tier.maxQuantity
                    ? String(tier.minQuantity)
                    : `${tier.minQuantity}–${tier.maxQuantity}`;
            }
            return `${tier.minQuantity}+`;
        },

        isTierAvailable(tier) {
            if (!tier || !this.inStock) return false;
            if (this.exceedsStock(tier.minQuantity)) {
                return false;
            }
            return tier.minQuantity <= this.maxQuantity;
        },

        selectPriceTier(minQuantity) {
            if (this.purchaseMode === "subscribe") return;
            const parsed = Number.parseInt(minQuantity, 10);
            if (!Number.isFinite(parsed) || parsed < 1) return;
            const matchingTier = this.priceTiers.find((t) => t.minQuantity === parsed);
            if (matchingTier && !this.isTierAvailable(matchingTier)) {
                this.statusAnnouncement = `Quantity tier ${this.formatTierRange(matchingTier)} exceeds available stock.`;
                return;
            }
            this.quantity = Math.min(parsed, this.maxQuantity);
            this.statusAnnouncement = `Quantity set to ${this.quantity}. Volume price ${this.formattedDisplayTotalPrice} each.`;
        },

        get maxQuantity() {
            const highestTierQty = this.priceTiers.reduce((max, t) => Math.max(max, Number(t.minQuantity) || 0), 0);
            const ceiling = Math.max(1, Number(this.maxLineItemQuantity) || 10000, highestTierQty);
            if (!this.trackStock) return ceiling;
            if (this.allowBackorder) {
                if (this.maxOrderableQuantity == null) return ceiling;
                return Math.max(1, Math.min(this.maxOrderableQuantity, ceiling));
            }
            return Math.max(1, Math.min(this.stockCount ?? ceiling, ceiling));
        },

        init() {
            this.syncSelectedOptionsFromVariant(this.currentVariant);
            this.clampQuantity();

            window.addEventListener("popstate", () => {
                const currentPath = window.location.pathname.toLowerCase();
                const matched = this.variants.find((v) => (v.url || this.productUrl || "").toLowerCase() === currentPath);
                if (matched && matched.id !== this.selectedVariantId) {
                    this.selectedVariantId = matched.id;
                    this.syncSelectedOptionsFromVariant(matched);
                    this.clampQuantity();
                    this.backInStockSuccess = "";
                    this.backInStockError = "";
                    this.syncReviewWidgetProductId(matched.id);
                    this.$nextTick(() => this.initGallerySwipers());
                    void this.loadProductUpsells();
                }
            });

            this._pageHideHandler = () => this.revokeAllUploadedFilePreviews();
            window.addEventListener("pagehide", this._pageHideHandler);

            this.$nextTick(() => {
                this.initGallerySwipers();
                this.initOptionSwipers();
                this.loadProductUpsells();
            });
        },

        destroy() {
            this.revokeAllUploadedFilePreviews();
            if (this._pageHideHandler) {
                window.removeEventListener("pagehide", this._pageHideHandler);
                this._pageHideHandler = null;
            }
        },

        revokeAllUploadedFilePreviews() {
            if (typeof URL === "undefined" || typeof URL.revokeObjectURL !== "function") return;
            for (const entry of Object.values(this.uploadedFiles || {})) {
                if (entry?.previewUrl) {
                    URL.revokeObjectURL(entry.previewUrl);
                }
            }
        },

        getSelectedOptionValue(optionAlias) {
            const option = this.variantOptions.find((item) => item.alias === optionAlias);
            const selectedValueId = this.selectedOptions[optionAlias];
            return option?.values?.find((value) => value.id === selectedValueId) || null;
        },

        getOptionLabel(optionAlias, optionName) {
            const selectedValue = this.getSelectedOptionValue(optionAlias);
            if (!selectedValue?.name) return optionName;

            return `${optionName}: ${selectedValue.name}`;
        },

        getSelectedSwatchImage() {
            for (const option of this.variantOptions) {
                if (option.uiType !== "image") continue;

                const selectedValueId = this.selectedOptions[option.alias];
                if (!selectedValueId) continue;

                const selectedValue = option.values?.find((value) => value.id === selectedValueId);
                if (selectedValue?.mediaUrl) return selectedValue.mediaUrl;
            }

            return null;
        },

        destroyGallerySwipers() {
            if (this.mainSwiper) {
                this.mainSwiper.destroy(true, true);
                this.mainSwiper = null;
            }

            if (this.thumbsSwiper) {
                this.thumbsSwiper.destroy(true, true);
                this.thumbsSwiper = null;
            }
        },

        initGallerySwipers() {
            this.destroyGallerySwipers();
            this.activeSlideIndex = 0;

            const thumbsEl = this.$refs.galleryThumbs;
            const mainEl = this.$refs.galleryMain;

            if (mainEl && typeof window.Swiper === "function") {
                if (thumbsEl) {
                    this.thumbsSwiper = new window.Swiper(thumbsEl, {
                        spaceBetween: 10,
                        slidesPerView: "auto",
                        freeMode: true,
                        watchSlidesProgress: true
                    });
                }

                this.mainSwiper = new window.Swiper(mainEl, {
                    spaceBetween: 10,
                    a11y: { enabled: true },
                    navigation: {
                        nextEl: mainEl.querySelector(".swiper-button-next"),
                        prevEl: mainEl.querySelector(".swiper-button-prev")
                    },
                    thumbs: this.thumbsSwiper ? { swiper: this.thumbsSwiper } : undefined,
                    on: {
                        slideChange: (swiper) => {
                            this.activeSlideIndex = swiper.activeIndex;
                        }
                    }
                });
            }
        },

        goToSlide(index) {
            if (this.mainSwiper) {
                this.mainSwiper.slideTo(index);
            }
            this.activeSlideIndex = index;
        },

        initOptionSwipers() {
            if (typeof window.Swiper !== "function") return;
            this.$el.querySelectorAll(".option-swiper").forEach((element) => {
                if (element.swiper) return;

                new window.Swiper(element, {
                    slidesPerView: "auto",
                    spaceBetween: 8,
                    freeMode: true,
                    navigation: {
                        nextEl: element.querySelector(".swiper-button-next"),
                        prevEl: element.querySelector(".swiper-button-prev")
                    }
                });
            });
        },

        selectOption(optionAlias, valueId) {
            this.selectedOptions = {
                ...this.selectedOptions,
                [optionAlias]: valueId
            };
            this.updateVariant();
        },

        toggleAddon(optionId, valueId, price, displayPrice, isChecked, isMultiSelect = true) {
            const nextAddon = { optionId, valueId, price, displayPrice };

            if (!isMultiSelect) {
                if (isChecked) {
                    this.selectedAddons = [
                        ...this.selectedAddons.filter((addon) => addon.optionId !== optionId),
                        nextAddon
                    ];
                } else {
                    this.selectedAddons = this.selectedAddons.filter(
                        (addon) => !(addon.optionId === optionId && addon.valueId === valueId)
                    );
                }

                if (this.getSelectedAddonsForOption(optionId).length > 0) {
                    this.clearAddonValidationError(optionId);
                }
                return;
            }

            if (isChecked) {
                if (!this.selectedAddons.find((addon) => addon.optionId === optionId && addon.valueId === valueId)) {
                    this.selectedAddons = [...this.selectedAddons, nextAddon];
                }
            } else {
                this.selectedAddons = this.selectedAddons.filter(
                    (addon) => !(addon.optionId === optionId && addon.valueId === valueId)
                );
            }

            if (this.getSelectedAddonsForOption(optionId).length > 0) {
                this.clearAddonValidationError(optionId);
            }
        },

        selectAddonRadio(optionId, valueId, price, displayPrice) {
            const remainingSelections = this.selectedAddons.filter((addon) => addon.optionId !== optionId);
            if (valueId) {
                this.selectedAddons = [...remainingSelections, { optionId, valueId, price, displayPrice }];
            } else {
                this.selectedAddons = remainingSelections;
            }

            if (this.getSelectedAddonsForOption(optionId).length > 0) {
                this.clearAddonValidationError(optionId);
            }
        },

        isAddonSelected(optionId, valueId) {
            return this.selectedAddons.some((addon) => addon.optionId === optionId && addon.valueId === valueId);
        },

        getSelectedAddonsForOption(optionId) {
            return this.selectedAddons.filter((addon) => addon.optionId === optionId);
        },

        getCustomProperty(key) {
            if (!key) return "";
            return this.customProperties[key] ?? "";
        },

        setCustomProperty(optionId, key, value) {
            if (!key) return;
            const stringValue = value ?? "";
            this.customProperties = {
                ...this.customProperties,
                [key]: stringValue
            };
            const trimmed = String(stringValue).trim();
            const option = this.addonOptions.find((item) => item.id === optionId);
            if (trimmed.length > 0 || !option?.isRequired) {
                this.clearAddonValidationError(optionId);
            }
        },

        isUploadingCustomFile(optionId) {
            return Boolean(this.uploadingFileOptions[optionId]);
        },

        getUploadedFileName(optionId) {
            return this.uploadedFiles[optionId]?.fileName || "";
        },

        getUploadedFilePreviewUrl(optionId) {
            return this.uploadedFiles[optionId]?.previewUrl || "";
        },

        getUploadedFileSize(optionId) {
            const bytes = this.uploadedFiles[optionId]?.sizeBytes;
            return typeof bytes === "number" && bytes > 0 ? formatUploadBytes(bytes) : "";
        },

        revokeUploadedFilePreview(optionId) {
            const existing = this.uploadedFiles[optionId];
            if (existing?.previewUrl && typeof URL !== "undefined" && typeof URL.revokeObjectURL === "function") {
                URL.revokeObjectURL(existing.previewUrl);
            }
        },

        clearCustomFile(optionId, key, inputId) {
            this.revokeUploadedFilePreview(optionId);

            const nextProps = { ...this.customProperties };
            delete nextProps[key];
            this.customProperties = nextProps;

            const nextFiles = { ...this.uploadedFiles };
            delete nextFiles[optionId];
            this.uploadedFiles = nextFiles;

            this.clearAddonValidationError(optionId);

            if (inputId) {
                const inputEl = document.getElementById(inputId);
                if (inputEl && "value" in inputEl) {
                    inputEl.value = "";
                }
            }
        },

        async uploadCustomFile(optionId, key, event) {
            const input = event?.target;
            const file = input?.files?.[0];
            if (!file) {
                return;
            }

            const option = this.addonOptions.find((item) => item.id === optionId);
            const optionName = option?.name || "file upload";

            const allowed = option?.allowedFileExtensions && option.allowedFileExtensions.length > 0
                ? option.allowedFileExtensions.map((ext) => {
                    const normalized = String(ext || "").trim().toLowerCase();
                    return normalized.startsWith(".") ? normalized : `.${normalized}`;
                })
                : DEFAULT_ALLOWED_UPLOAD_EXTENSIONS;

            const fileNameLower = (file.name || "").toLowerCase();
            const dotIndex = fileNameLower.lastIndexOf(".");
            const fileExt = dotIndex >= 0 ? fileNameLower.slice(dotIndex) : "";
            if (!fileExt || !allowed.includes(fileExt)) {
                this.clearCustomFile(optionId, key);
                this.addonValidationErrors = {
                    ...this.addonValidationErrors,
                    [optionId]: `File type is not allowed for ${optionName}. Accepted: ${allowed.join(", ")}.`
                };
                if (input) input.value = "";
                return;
            }

            const effectiveMaxBytes = option?.maxFileSizeBytes && option.maxFileSizeBytes > 0
                ? Math.min(option.maxFileSizeBytes, HARD_MAX_UPLOAD_BYTES)
                : DEFAULT_MAX_UPLOAD_BYTES;
            if (file.size > effectiveMaxBytes) {
                this.clearCustomFile(optionId, key);
                this.addonValidationErrors = {
                    ...this.addonValidationErrors,
                    [optionId]: `File exceeds the maximum permitted size (${formatUploadBytes(effectiveMaxBytes)}) for ${optionName}.`
                };
                if (input) input.value = "";
                return;
            }

            const api = getApi();
            if (!api?.basket?.uploadCustomFile) return;

            this.clearAddonValidationError(optionId);
            this.uploadingFileOptions = { ...this.uploadingFileOptions, [optionId]: true };
            try {
                const result = await api.basket.uploadCustomFile(file, this.selectedVariantId, optionId);
                if (result.success && result.data?.opaqueToken) {
                    this.revokeUploadedFilePreview(optionId);
                    const isImageFile =
                        (typeof file.type === "string" && file.type.startsWith("image/")) ||
                        IMAGE_UPLOAD_EXTENSIONS.has(fileExt);
                    const previewUrl = isImageFile && typeof URL !== "undefined" && typeof URL.createObjectURL === "function"
                        ? URL.createObjectURL(file)
                        : "";
                    this.customProperties = {
                        ...this.customProperties,
                        [key]: result.data.opaqueToken
                    };
                    this.uploadedFiles = {
                        ...this.uploadedFiles,
                        [optionId]: {
                            fileName: result.data.originalFileName || file.name,
                            token: result.data.opaqueToken,
                            sizeBytes: result.data.sizeBytes || file.size,
                            previewUrl
                        }
                    };
                    this.clearAddonValidationError(optionId);
                } else {
                    this.clearCustomFile(optionId, key);
                    this.addonValidationErrors = {
                        ...this.addonValidationErrors,
                        [optionId]: result.error || `Unable to upload file for ${optionName}.`
                    };
                    if (input) input.value = "";
                }
            } catch (error) {
                console.error("Custom file upload failed:", error);
                this.clearCustomFile(optionId, key);
                this.addonValidationErrors = {
                    ...this.addonValidationErrors,
                    [optionId]: `Unable to upload file for ${optionName}.`
                };
                if (input) input.value = "";
            } finally {
                const nextUploading = { ...this.uploadingFileOptions };
                delete nextUploading[optionId];
                this.uploadingFileOptions = nextUploading;
            }
        },

        validateRequiredAddons() {
            const validationErrors = {};
            let firstInvalidOptionId = null;

            for (const option of this.addonOptions) {
                const inputType = String(option.inputType || "Select");
                const optionName = option.name || "required option";

                if (inputType === "Select") {
                    if (option.isRequired === true && this.getSelectedAddonsForOption(option.id).length === 0) {
                        validationErrors[option.id] = `Please select at least one value for ${optionName}.`;
                        firstInvalidOptionId ??= option.id;
                    }
                    continue;
                }

                if (this.isUploadingCustomFile(option.id)) {
                    validationErrors[option.id] = `Please wait for ${optionName} to finish uploading.`;
                    firstInvalidOptionId ??= option.id;
                    continue;
                }

                const key = option.propertyKey || option.alias || option.name || option.id;
                const value = String(this.customProperties[key] ?? "").trim();

                if (option.isRequired === true && !value) {
                    validationErrors[option.id] = inputType === "FileUpload"
                        ? `Please upload a file for ${optionName}.`
                        : `Please provide a value for ${optionName}.`;
                    firstInvalidOptionId ??= option.id;
                    continue;
                }

                if (!value) {
                    continue;
                }

                if (option.maxLength && option.maxLength > 0 && value.length > option.maxLength) {
                    validationErrors[option.id] = `${optionName} must be ${option.maxLength} characters or fewer.`;
                    firstInvalidOptionId ??= option.id;
                    continue;
                }

                if (inputType === "Number" && !DECIMAL_NUMBER_REGEX.test(value)) {
                    validationErrors[option.id] = `${optionName} must be a valid number.`;
                    firstInvalidOptionId ??= option.id;
                    continue;
                }

                if (inputType === "Date" && !isValidIsoDateString(value)) {
                    validationErrors[option.id] = `${optionName} must be a valid date.`;
                    firstInvalidOptionId ??= option.id;
                    continue;
                }

                if (option.validationRegex) {
                    try {
                        const pattern = new RegExp(option.validationRegex);
                        if (!pattern.test(value)) {
                            validationErrors[option.id] = `${optionName} is not in the required format.`;
                            firstInvalidOptionId ??= option.id;
                        }
                    } catch {
                        // Ignore invalid merchant regex on client; backend validates safely with timeout
                    }
                }
            }

            this.addonValidationErrors = validationErrors;

            if (firstInvalidOptionId) {
                this.$nextTick(() => {
                    const container = document.getElementById(`addon-group-${firstInvalidOptionId}`);
                    const focusable = container?.querySelector("input, textarea, select, button");
                    focusable?.focus();
                });
            }

            return Object.keys(validationErrors).length === 0;
        },

        getAddonValidationError(optionId) {
            return this.addonValidationErrors[optionId] || "";
        },

        clearAddonValidationError(optionId) {
            if (!this.addonValidationErrors[optionId]) return;

            const nextErrors = { ...this.addonValidationErrors };
            delete nextErrors[optionId];
            this.addonValidationErrors = nextErrors;
        },

        findMatchingVariant(selectedValueIds) {
            const normalizedSelected = new Set(selectedValueIds.map((id) => id.trim().toLowerCase()));
            return this.variants.find((item) => {
                const itemSet = parseOptionKeySet(item.variantOptionsKey);
                if (itemSet.size !== normalizedSelected.size) return false;
                for (const id of normalizedSelected) {
                    if (!itemSet.has(id)) return false;
                }
                return true;
            });
        },

        syncReviewWidgetProductId(variantId) {
            if (!variantId || typeof document === "undefined") return;
            document.querySelectorAll("merchello-product-reviews").forEach((el) => {
                el.setAttribute("product-id", variantId);
            });
        },

        updateVariant() {
            const selectedValueIds = this.variantOptions
                .map((option) => this.selectedOptions[option.alias])
                .filter((id) => id);

            if (selectedValueIds.length !== this.variantOptions.length) return;

            const variant = this.findMatchingVariant(selectedValueIds);

            if (variant) {
                const variantChanged = this.selectedVariantId !== variant.id;
                this.selectedVariantId = variant.id;
                this.syncSelectedOptionsFromVariant(variant);
                this.clampQuantity();
                this.syncReviewWidgetProductId(variant.id);

                const newUrl = variant.url || this.productUrl;
                if (newUrl && window.location.pathname !== newUrl) {
                    window.history.pushState({}, "", newUrl);
                }

                const stockLabel = !this.canShipToLocation
                    ? this.localizedStrings.doesNotShipToCountry
                    : this.inStock
                        ? (this.isPreOrder || this.isEffectiveBackorder)
                            ? ((!this.isPreOrder && !this.isBackorder && this.isEffectiveBackorder)
                                ? this.localizedStrings.availableOnBackorder
                                : (this.availabilityMessage || (this.isPreOrder ? this.localizedStrings.preOrder : this.localizedStrings.availableOnBackorder)))
                            : this.localizedStrings.inStock
                        : this.localizedStrings.outOfStock;
                const priceAnnouncement = this.isZeroUpfrontTrialActive
                    ? `${this.formattedDueTodayLabel} ${this.formattedZeroUpfrontRecurringLabel}`.trim()
                    : this.formattedDisplayTotalPrice;
                this.statusAnnouncement = `${variant.name || "Variant"} selected, ${priceAnnouncement}, ${stockLabel}`;

                this.$nextTick(() => {
                    setTimeout(() => this.initGallerySwipers(), 50);
                });

                if (variantChanged) {
                    this.backInStockSuccess = "";
                    this.backInStockError = "";
                    void this.loadProductUpsells();
                }
            }
        },

        async subscribeBackInStock() {
            if (this.backInStockSubmitting || !this.selectedVariantId) return;
            const email = (this.backInStockEmail || "").trim();
            if (!email || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email)) {
                this.backInStockError = this.localizedStrings.backInStockInvalidEmail;
                this.backInStockSuccess = "";
                return;
            }

            this.backInStockSubmitting = true;
            this.backInStockError = "";
            this.backInStockSuccess = "";

            try {
                const headers = {
                    "Content-Type": "application/json",
                    "X-Requested-With": "fetch"
                };
                const storeKey = window.merchelloStore?.storeKey?.trim()
                    || document.querySelector('meta[name="merchello-store"]')?.content?.trim();
                if (storeKey) {
                    headers["X-Merchello-Store"] = storeKey;
                }

                const res = await fetch("/api/merchello/storefront/back-in-stock/subscribe", {
                    method: "POST",
                    credentials: "same-origin",
                    headers,
                    body: JSON.stringify({
                        productId: this.selectedVariantId,
                        email,
                        culture: this.culture || null,
                        website: this.backInStockTrap || null
                    })
                });

                let data = null;
                try {
                    data = await res.json();
                } catch {
                    data = null;
                }

                if (!res.ok || !data?.success) {
                    this.backInStockError = data?.message || this.localizedStrings.backInStockError;
                    return;
                }

                this.backInStockSuccess = data.alreadySubscribed
                    ? this.localizedStrings.backInStockAlreadySubscribed
                    : this.localizedStrings.backInStockSuccess;
                this.statusAnnouncement = this.backInStockSuccess;
            } catch {
                this.backInStockError = this.localizedStrings.backInStockError;
            } finally {
                this.backInStockSubmitting = false;
            }
        },

        syncSelectedOptionsFromVariant(variant) {
            if (!variant?.variantOptionsKey) return;

            const variantValueIds = parseOptionKeySet(variant.variantOptionsKey);

            const nextSelectedOptions = { ...this.selectedOptions };
            this.variantOptions.forEach((option) => {
                const matchingValue = option.values?.find((value) => variantValueIds.has(value.id.toLowerCase()));
                if (matchingValue) {
                    nextSelectedOptions[option.alias] = matchingValue.id;
                }
            });

            this.selectedOptions = nextSelectedOptions;
        },

        clampQuantity() {
            const parsed = Number.parseInt(this.quantity, 10);
            if (!Number.isFinite(parsed) || parsed < 1) {
                this.quantity = 1;
            } else if (parsed > this.maxQuantity) {
                this.quantity = this.maxQuantity;
            } else {
                this.quantity = parsed;
            }
        },

        async addToCart() {
            if (!this.inStock || this.isLoading) return;

            this.clampQuantity();

            if (!this.validateRequiredAddons()) {
                const errorValues = Object.values(this.addonValidationErrors).filter(Boolean);
                const toastMessage = errorValues.length === 1
                    ? errorValues[0]
                    : "Please fix the highlighted customization options before adding to basket.";
                Alpine.store("toast").show(toastMessage, "danger");
                return;
            }

            const api = getApi();
            if (!api) return;

            this.isLoading = true;

            try {
                // Without a stock count the quantity has no maximum, so ask before it goes into the basket
                if (this.trackStock && this.stockCount === null && this.quantity > 1) {
                    const availability = await api.products.checkAvailability(this.selectedVariantId, { quantity: this.quantity });
                    if (availability.success && !availability.data.hasStock) {
                        Alpine.store("toast").show(availability.data.message || this.localizedStrings.outOfStock, "danger");
                        return;
                    }
                }

                const submittedCustomProperties = {};
                for (const [key, rawVal] of Object.entries(this.customProperties || {})) {
                    const trimmedVal = String(rawVal ?? "").trim();
                    if (trimmedVal.length > 0) {
                        submittedCustomProperties[key] = trimmedVal;
                    }
                }

                const addPayload = {
                    productId: this.selectedVariantId,
                    quantity: this.quantity,
                    addons: this.selectedAddons.map((addon) => ({
                        optionId: addon.optionId,
                        valueId: addon.valueId
                    })),
                    ...(this.purchaseMode === "subscribe" && this.selectedSellingPlanId
                        ? { sellingPlanId: this.selectedSellingPlanId }
                        : {}),
                    ...(Object.keys(submittedCustomProperties).length > 0
                        ? { customProperties: submittedCustomProperties }
                        : {})
                };

                const result = await api.basket.add(addPayload);

                if (result.success && result.data.success) {
                    Alpine.store("basket").update(
                        result.data.itemCount,
                        result.data.displayTotal ?? result.data.total,
                        result.data.formattedDisplayTotal || result.data.formattedTotal,
                        { action: "add", productId: this.selectedVariantId, openCart: false }
                    );
                    Alpine.store("toast").show(
                        "Added to basket",
                        "success",
                        4500,
                        { label: "View Basket", href: window.merchelloStore?.basketUrl || "/basket" }
                    );
                } else {
                    Alpine.store("toast").show(
                        result.data?.message || result.error || "Failed to add to basket",
                        "danger"
                    );
                }
            } catch (error) {
                console.error("Add to cart error:", error);
                Alpine.store("toast").show("An error occurred. Please try again.", "danger");
            } finally {
                this.isLoading = false;
            }
        },

        incrementQuantity() {
            if (this.quantity < this.maxQuantity) {
                this.quantity += 1;
            }
        },

        decrementQuantity() {
            if (this.quantity > 1) {
                this.quantity -= 1;
            }
        },

        isSafeProductUrl(url) {
            return isSafeProductUrl(url);
        },

        getUpsellStyle(suggestion, elementKey) {
            return buildSanitizedUpsellStyle(suggestion?.displayStyles?.productPage, elementKey);
        },

        async loadProductUpsells() {
            const targetId = this.selectedVariantId || this.productId;
            if (!targetId) return;

            const api = getApi();
            if (!api) return;

            const reqId = ++this.upsellRequestId;
            this.upsellsLoading = true;
            try {
                const result = await api.upsells.getProductSuggestions(targetId);
                if (reqId !== this.upsellRequestId) return;
                if (result.success) {
                    this.upsellSuggestions = (result.data || []).filter(
                        (s) => (s.products && s.products.length > 0) || Boolean(s.message && s.message.trim())
                    );
                    this.trackProductUpsellImpressions();
                }
            } catch (error) {
                console.error("Failed to load product upsells:", error);
            } finally {
                if (reqId === this.upsellRequestId) {
                    this.upsellsLoading = false;
                }
            }
        },

        trackProductUpsellImpressions() {
            const api = getApi();
            if (!api) return;

            const events = [];
            for (const suggestion of this.upsellSuggestions) {
                for (const product of suggestion.products || []) {
                    const key = `${suggestion.upsellRuleId}:${product.productId}`;
                    if (this.trackedUpsellKeys.has(key)) continue;
                    this.trackedUpsellKeys.add(key);
                    events.push({
                        upsellRuleId: suggestion.upsellRuleId,
                        eventType: "Impression",
                        productId: product.productId,
                        displayLocation: 4
                    });
                }
            }

            if (events.length > 0) {
                api.upsells.recordEvents(events);
            }
        },

        trackProductUpsellClick(upsellRuleId, productId) {
            const api = getApi();
            if (!api) return;

            api.upsells.recordEvents([{
                upsellRuleId,
                eventType: "Click",
                productId,
                displayLocation: 4
            }]);
        }
    };
    });
}
