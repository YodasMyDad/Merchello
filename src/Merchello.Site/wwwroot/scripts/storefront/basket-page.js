function getApi() {
    return window.MerchelloApi;
}

const SAFE_COLOR_REGEX = /^(?:#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})|rgba?\(\s*\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|hsla?\(\s*\d{1,3}(?:deg|rad|grad|turn)?(?:\s*,\s*|\s+)\d{1,3}%(?:\s*,\s*|\s+)\d{1,3}%(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|transparent|[a-zA-Z]{3,24})$/;
const ALLOWED_BORDER_STYLES = new Set(["none", "solid", "dashed", "dotted", "double"]);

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
    if (!trimmed || trimmed.includes("\\")) return false;
    if (trimmed.startsWith("/") && !trimmed.startsWith("//")) {
        try {
            const parsed = new URL(trimmed, window.location.origin);
            return parsed.origin === window.location.origin;
        } catch {
            return false;
        }
    }
    try {
        const parsed = new URL(trimmed);
        return parsed.protocol === "https:" || parsed.protocol === "http:";
    } catch {
        return false;
    }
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

export function registerBasketPage(Alpine) {
    Alpine.data("basketPage", (configArg, itemMetaArg) => {
        const config = configArg && typeof configArg === "object" ? configArg : readJsonScript("basket-page-config", {});
        const itemMeta = itemMetaArg && typeof itemMetaArg === "object" ? itemMetaArg : readJsonScript("basket-item-meta", {});
        const locBundle = readJsonScript("basket-page-strings", { culture: "", strings: {} });
        const locStrings = locBundle.strings || {};
        const locCulture = locBundle.culture || undefined;
        return {
        items: config.items || [],
        appliedDiscounts: config.appliedDiscounts || [],
        pendingDiscountCode: config.pendingDiscountCode || null,
        pendingDiscountDismissed: false,
        discountCodeInput: "",
        isApplyingDiscount: false,
        removingDiscountId: null,
        discountMessage: "",
        discountMessageType: "info",
        itemMeta: itemMeta || {},
        subTotal: config.subTotal || 0,
        discount: config.discount || 0,
        tax: config.tax || 0,
        total: config.total || 0,
        formattedSubTotal: config.formattedSubTotal || "",
        formattedDiscount: config.formattedDiscount || "",
        formattedTax: config.formattedTax || "",
        formattedTotal: config.formattedTotal || "",
        formattedDisplaySubTotal: config.formattedDisplaySubTotal || "",
        formattedDisplayDiscount: config.formattedDisplayDiscount || "",
        formattedDisplayTax: config.formattedDisplayTax || "",
        formattedDisplayTotal: config.formattedDisplayTotal || "",
        currencySymbol: config.displayCurrencySymbol || config.currencySymbol || "$",
        displayCurrencyCode: config.displayCurrencyCode || config.currency || "",
        itemCount: config.itemCount || 0,
        isEmpty: config.isEmpty ?? true,
        updatingItemId: null,
        removingItemId: null,
        isClearing: false,
        confirmingClear: false,
        liveMessage: "",

        itemAvailability: config.itemAvailability || {},
        allItemsAvailable: config.allItemsAvailable ?? true,
        regions: [],
        selectedRegion: "",
        isLoadingAvailability: false,

        upsellSuggestions: [],
        upsellsLoading: false,
        trackedUpsellKeys: new Set(),

        displayTotal: config.displayTotal || 0,
        displayTax: config.displayTax || 0,
        displayEstimatedShipping: 0,
        formattedDisplayEstimatedShipping: "",
        shippingGroupCount: 0,
        isLoadingShipping: false,
        hasShippingEstimate: false,

        displayPricesIncTax: config.displayPricesIncTax || false,
        taxInclusiveDisplaySubTotal: config.taxInclusiveDisplaySubTotal || 0,
        formattedTaxInclusiveDisplaySubTotal: config.formattedTaxInclusiveDisplaySubTotal || "",
        taxInclusiveDisplayShipping: config.taxInclusiveDisplayShipping || 0,
        formattedTaxInclusiveDisplayShipping: config.formattedTaxInclusiveDisplayShipping || "",
        taxInclusiveDisplayDiscount: config.taxInclusiveDisplayDiscount || 0,
        formattedTaxInclusiveDisplayDiscount: config.formattedTaxInclusiveDisplayDiscount || "",
        taxIncludedMessage: config.taxIncludedMessage || null,

        get productItems() {
            return this.items.filter((item) => item.lineItemType === "Product" || item.lineItemType === "Custom");
        },

        getItemMeta(sku) {
            if (!sku) return null;
            return this.itemMeta[sku] || this.itemMeta[sku.toUpperCase()] || this.itemMeta[sku.toLowerCase()] || null;
        },

        getItemImage(sku) {
            return this.getItemMeta(sku)?.imageUrl || null;
        },

        getItemUrl(sku) {
            const url = this.getItemMeta(sku)?.productUrl;
            return isSafeProductUrl(url) ? url : null;
        },

        getAddonsForProduct(productLineItemId, productSku) {
            return this.items.filter((item) => {
                if (item.lineItemType !== "Addon") return false;

                if (item.parentLineItemId && productLineItemId) {
                    return item.parentLineItemId === productLineItemId;
                }

                return !!productSku && item.dependentLineItemSku === productSku;
            });
        },

        formatCustomPropertyKey(key) {
            const raw = String(key ?? "").trim();
            if (!raw) return "";
            if (/\s/.test(raw) && !raw.includes("_") && !raw.includes("-")) {
                return raw;
            }
            return raw
                .replace(/[_-]+/g, " ")
                .replace(/([a-z])([A-Z])/g, "$1 $2")
                .replace(/([A-Za-z])(\d)/g, "$1 $2")
                .replace(/(\d)([A-Za-z])/g, "$1 $2")
                .replace(/\s+/g, " ")
                .trim()
                .split(" ")
                .map((word) => (word.length > 0 ? word.charAt(0).toUpperCase() + word.slice(1) : ""))
                .join(" ");
        },

        getCustomPropertyEntries(item) {
            if (!item?.customProperties || typeof item.customProperties !== "object") return [];
            const opaqueUploadPattern = /^[0-9a-f]{32}\.([a-z0-9]{1,10})$/i;
            const uploadPrefix = "merchello-upload:";
            return Object.entries(item.customProperties).map(([key, value]) => {
                const raw = String(value ?? "").trim();
                let display = raw;
                if (raw.toLowerCase().startsWith(uploadPrefix)) {
                    const rest = raw.slice(uploadPrefix.length);
                    const colonIdx = rest.indexOf(":");
                    const candidate = colonIdx >= 0 ? rest.slice(colonIdx + 1) : rest;
                    display = candidate.split(/[\\/]/).pop()?.trim() || "Uploaded file";
                } else {
                    const match = opaqueUploadPattern.exec(raw);
                    if (match) {
                        display = match[1] ? `Uploaded file (${match[1].toUpperCase()})` : "Uploaded file";
                    }
                }
                const isTruncated = display.length > 140;
                const preview = isTruncated ? `${display.slice(0, 140).trimEnd()}…` : display;
                return {
                    key,
                    label: this.formatCustomPropertyKey(key),
                    value: preview,
                    fullValue: display,
                    isTruncated
                };
            });
        },

        isItemAvailable(lineItemId) {
            const availability = this.itemAvailability[lineItemId];
            return availability ? availability.canShipToLocation && availability.hasStock : true;
        },

        getItemMessage(lineItemId) {
            return this.itemAvailability[lineItemId]?.message || "";
        },

        formatUtcReleaseDate(isoDate) {
            if (!isoDate) return "";
            const parsed = new Date(isoDate);
            if (Number.isNaN(parsed.getTime())) return "";
            try {
                return parsed.toLocaleDateString(locCulture || undefined, {
                    year: "numeric",
                    month: "short",
                    day: "numeric",
                    timeZone: "UTC"
                });
            } catch {
                return parsed.toISOString().slice(0, 10);
            }
        },

        getBackorderLabel(item) {
            if (!item) return "";
            const avail = this.itemAvailability[item.id];
            const isPreOrder = Boolean(avail?.isPreOrder || item.isPreOrder);
            const isBackorder = Boolean(avail?.isBackorder || item.isBackorder);
            if (!isPreOrder && !isBackorder) return "";

            const releaseDate = avail?.expectedReleaseDateUtc || item.expectedReleaseDateUtc || null;
            const formattedDate = this.formatUtcReleaseDate(releaseDate);
            if (isPreOrder) {
                const tmpl = locStrings.preOrderExpected || "Pre-Order — Expected {0}";
                return formattedDate ? tmpl.replace("{0}", formattedDate) : (locStrings.preOrder || "Pre-Order");
            }

            const tmpl = locStrings.backorderExpected || "Backorder — Expected {0}";
            return formattedDate ? tmpl.replace("{0}", formattedDate) : (locStrings.availableOnBackorder || "Available on Backorder");
        },

        get hasBackorderOrPreOrderItems() {
            return this.productItems.some((item) => Boolean(this.getBackorderLabel(item)));
        },

        get backorderOrderNotice() {
            return locStrings.backorderOrderNotice ||
                "One or more items in your order are on backorder or pre-order and will ship as soon as stock arrives.";
        },

        get discountCodePlaceholder() {
            return locStrings.discountCodePlaceholder || "Discount code";
        },

        get applyLabel() {
            return locStrings.apply || "Apply";
        },

        get applyingLabel() {
            return locStrings.applying || "Applying...";
        },

        get autoLabel() {
            return locStrings.autoLabel || "Auto";
        },

        get dismissPendingDiscountAria() {
            return locStrings.dismissPendingDiscountAria || "Dismiss discount code notice";
        },

        get formattedPendingDiscountNotice() {
            if (!this.pendingDiscountCode) return "";
            const tmpl = locStrings.pendingDiscountCodeNotice ||
                'Discount code "{0}" will apply automatically once eligibility requirements are met.';
            return tmpl.replace("{0}", this.pendingDiscountCode);
        },

        dismissPendingDiscount() {
            this.pendingDiscountDismissed = true;
        },

        formatThenRecurring(formattedRecurring) {
            if (!formattedRecurring) return "";
            const tmpl = locStrings.thenRecurring || "then {0}";
            return tmpl.replace("{0}", formattedRecurring);
        },

        formatRemoveDiscountAria(disc) {
            const label = disc?.code || disc?.name || "";
            const tmpl = locStrings.removeDiscountAria || "Remove discount {0}";
            return tmpl.replace("{0}", label);
        },

        formatAddonPrice(addon) {
            if (!addon) return "";
            const formatted = String(
                addon.formattedDisplayUnitPriceWithAddons ||
                addon.formattedDisplayUnitPrice ||
                addon.formattedUnitPrice ||
                ""
            ).trim();
            if (!formatted) return "";
            const numericPrice = addon.displayUnitPrice ?? addon.unitPrice ?? 0;
            if (formatted.startsWith("+") || formatted.startsWith("-")) {
                return `(${formatted})`;
            }
            return numericPrice >= 0 ? `(+${formatted})` : `(-${formatted})`;
        },

        get estimatedTotal() {
            return this.displayTotal;
        },

        get formattedEstimatedTotal() {
            return this.formattedDisplayTotal;
        },

        init() {
            Alpine.store("basket").update(
                this.itemCount,
                this.displayTotal ?? this.total,
                this.formattedDisplayTotal || this.formattedTotal,
                { action: "sync" }
            );

            window.addEventListener("pageshow", (event) => {
                if (event.persisted) {
                    this.refreshBasket();
                }
            });

            let basketRefreshScheduled = false;
            window.addEventListener("merchello:cart-updated", (event) => {
                if (
                    event?.detail?.originId === Alpine.store("basket").originId ||
                    event?.detail?.source === "alpine-store"
                ) {
                    return;
                }
                if (basketRefreshScheduled) return;
                basketRefreshScheduled = true;
                queueMicrotask(() => {
                    basketRefreshScheduled = false;
                    void this.refreshBasket();
                });
            });

            this.$nextTick(async () => {
                let attempts = 0;
                while (!Alpine.store("country").code && attempts < 25) {
                    await new Promise((resolve) => setTimeout(resolve, 100));
                    attempts += 1;
                }

                await this.fetchRegions();
                if (!this.isEmpty) {
                    await this.fetchEstimatedShipping();
                    await this.loadUpsells();
                }
            });
        },

        async fetchRegions() {
            const api = getApi();
            if (!api) return;

            const countryStore = Alpine.store("country");
            const countryCode = countryStore.code;
            if (!countryCode) return;

            const result = await api.shipping.getRegions(countryCode);
            if (result.success) {
                this.regions = result.data || [];
                if (
                    countryStore.regionCode &&
                    this.regions.some((r) => r.regionCode === countryStore.regionCode)
                ) {
                    this.selectedRegion = countryStore.regionCode;
                }
            }
        },

        async checkBasketAvailability() {
            const api = getApi();
            if (!api) return;

            const countryCode = Alpine.store("country").code;
            if (!countryCode || this.isEmpty) return;

            this.isLoadingAvailability = true;
            try {
                const result = await api.basket.checkAvailability(countryCode, this.selectedRegion);
                if (result.success && result.data) {
                    this.allItemsAvailable = result.data.allItemsAvailable;
                    this.itemAvailability = {};
                    (result.data.items || []).forEach((item) => {
                        this.itemAvailability[item.lineItemId] = item;
                    });
                }
            } catch (error) {
                console.error("Failed to check basket availability:", error);
            } finally {
                this.isLoadingAvailability = false;
            }

            await this.fetchEstimatedShipping();
            await this.loadUpsells();
        },

        async fetchEstimatedShipping() {
            const api = getApi();
            if (!api) return;

            const countryCode = Alpine.store("country").code;
            if (!countryCode || this.isEmpty) {
                this.hasShippingEstimate = false;
                return;
            }

            this.isLoadingShipping = true;
            try {
                const result = await api.basket.getEstimatedShipping(countryCode, this.selectedRegion);
                if (result.success && result.data?.success) {
                    const data = result.data;
                    this.displayEstimatedShipping = data.displayEstimatedShipping || 0;
                    this.formattedDisplayEstimatedShipping = data.formattedDisplayEstimatedShipping || "";
                    this.shippingGroupCount = data.groupCount || 0;
                    this.hasShippingEstimate = true;

                    if (data.displayTotal !== undefined && data.displayTotal !== null) {
                        this.displayTotal = data.displayTotal;
                        this.formattedDisplayTotal = data.formattedDisplayTotal || "";
                    }

                    if (data.displayTax !== undefined) {
                        this.displayTax = data.displayTax;
                        this.formattedDisplayTax = data.formattedDisplayTax || "";
                    }

                    if (data.displayPricesIncTax !== undefined) {
                        this.displayPricesIncTax = data.displayPricesIncTax;
                    }
                    if (data.taxInclusiveDisplaySubTotal !== undefined) {
                        this.taxInclusiveDisplaySubTotal = data.taxInclusiveDisplaySubTotal;
                        this.formattedTaxInclusiveDisplaySubTotal = data.formattedTaxInclusiveDisplaySubTotal || "";
                    }
                    if (data.taxInclusiveDisplayShipping !== undefined) {
                        this.taxInclusiveDisplayShipping = data.taxInclusiveDisplayShipping;
                        this.formattedTaxInclusiveDisplayShipping = data.formattedTaxInclusiveDisplayShipping || "";
                    }
                    if (data.taxInclusiveDisplayDiscount !== undefined) {
                        this.taxInclusiveDisplayDiscount = data.taxInclusiveDisplayDiscount;
                        this.formattedTaxInclusiveDisplayDiscount = data.formattedTaxInclusiveDisplayDiscount || "";
                    }
                    if (data.taxIncludedMessage !== undefined) {
                        this.taxIncludedMessage = data.taxIncludedMessage;
                    }
                } else {
                    this.hasShippingEstimate = false;
                }
            } catch (error) {
                console.error("Failed to fetch estimated shipping:", error);
                this.hasShippingEstimate = false;
            } finally {
                this.isLoadingShipping = false;
            }
        },

        async refreshBasket() {
            const api = getApi();
            if (!api) return;

            const countryCode = Alpine.store("country").code || undefined;
            const regionCode = this.selectedRegion || undefined;

            const result = await api.basket.get({
                includeAvailability: true,
                countryCode,
                regionCode
            });
            if (result.success && result.data) {
                this.updateFromResponse(result.data);
                if (!this.isEmpty) {
                    await this.fetchEstimatedShipping();
                    await this.loadUpsells();
                } else {
                    this.hasShippingEstimate = false;
                    this.upsellSuggestions = [];
                }
            }
        },

        updateFromResponse(data) {
            this.items = data.items || [];
            this.appliedDiscounts = data.appliedDiscounts || [];
            const nextPending = data.pendingDiscountCode || null;
            if (nextPending !== this.pendingDiscountCode) {
                this.pendingDiscountDismissed = false;
            }
            this.pendingDiscountCode = nextPending;
            this.subTotal = data.subTotal;
            this.discount = data.discount;
            this.tax = data.tax;
            this.total = data.total;
            this.displayTotal = data.displayTotal || 0;
            this.formattedSubTotal = data.formattedSubTotal;
            this.formattedDiscount = data.formattedDiscount;
            this.formattedTax = data.formattedTax;
            this.formattedTotal = data.formattedTotal;
            this.formattedDisplaySubTotal = data.formattedDisplaySubTotal || "";
            this.formattedDisplayDiscount = data.formattedDisplayDiscount || "";
            this.formattedDisplayTax = data.formattedDisplayTax || "";
            this.formattedDisplayTotal = data.formattedDisplayTotal || "";
            this.currencySymbol = data.displayCurrencySymbol || data.currencySymbol || this.currencySymbol;
            if (data.displayCurrencyCode || data.currency) {
                this.displayCurrencyCode = data.displayCurrencyCode || data.currency;
            }
            this.itemCount = data.itemCount;
            this.isEmpty = data.isEmpty;

            if (data.allItemsAvailable !== undefined) {
                this.allItemsAvailable = data.allItemsAvailable;
            } else if (this.isEmpty) {
                this.allItemsAvailable = true;
            }

            if (data.itemAvailability !== undefined && data.itemAvailability !== null) {
                this.itemAvailability = data.itemAvailability;
            } else if (this.isEmpty) {
                this.itemAvailability = {};
            }

            this.displayPricesIncTax = data.displayPricesIncTax || false;
            this.taxInclusiveDisplaySubTotal = data.taxInclusiveDisplaySubTotal || 0;
            this.formattedTaxInclusiveDisplaySubTotal = data.formattedTaxInclusiveDisplaySubTotal || "";
            this.taxInclusiveDisplayShipping = data.taxInclusiveDisplayShipping || 0;
            this.formattedTaxInclusiveDisplayShipping = data.formattedTaxInclusiveDisplayShipping || "";
            this.taxInclusiveDisplayDiscount = data.taxInclusiveDisplayDiscount || 0;
            this.formattedTaxInclusiveDisplayDiscount = data.formattedTaxInclusiveDisplayDiscount || "";
            this.taxIncludedMessage = data.taxIncludedMessage || null;

            Alpine.store("basket").update(
                data.itemCount,
                data.displayTotal ?? data.total,
                data.formattedDisplayTotal || data.formattedTotal,
                { action: "sync" }
            );
        },

        async updateQuantity(itemId, newQuantity) {
            const api = getApi();
            if (!api) return;

            const parsedQty = Number.parseInt(newQuantity, 10);
            if (!Number.isFinite(parsedQty) || parsedQty < 1) {
                await this.removeItem(itemId);
                return;
            }

            this.updatingItemId = itemId;
            try {
                const result = await api.basket.updateQuantity(itemId, parsedQty);

                if (result.success && result.data.success) {
                    await this.refreshBasket();
                    this.liveMessage = `Basket updated. Total is now ${this.formattedEstimatedTotal}.`;
                    Alpine.store("toast").show("Quantity updated", "success");
                } else {
                    Alpine.store("toast").show(
                        result.data?.message || result.error || "Failed to update quantity",
                        "danger"
                    );
                }
            } catch (error) {
                console.error("Update quantity error:", error);
                Alpine.store("toast").show("An error occurred", "danger");
            } finally {
                this.updatingItemId = null;
            }
        },

        async removeItem(itemId) {
            const api = getApi();
            if (!api) return;

            this.removingItemId = itemId;
            try {
                const result = await api.basket.remove(itemId);

                if (result.success && result.data.success) {
                    await this.refreshBasket();
                    this.liveMessage = this.isEmpty
                        ? "Item removed. Your basket is now empty."
                        : `Item removed. Basket now has ${this.itemCount} ${this.itemCount === 1 ? "item" : "items"}.`;
                    Alpine.store("toast").show("Item removed", "success");
                } else {
                    Alpine.store("toast").show(
                        result.data?.message || result.error || "Failed to remove item",
                        "danger"
                    );
                }
            } catch (error) {
                console.error("Remove item error:", error);
                Alpine.store("toast").show("An error occurred", "danger");
            } finally {
                this.removingItemId = null;
            }
        },

        async clearBasket() {
            const api = getApi();
            if (!api || this.isClearing) return;

            this.isClearing = true;
            this.confirmingClear = false;
            try {
                const result = await api.basket.clear();
                if (result.success && result.data?.success) {
                    await this.refreshBasket();
                    this.liveMessage = "Your basket has been cleared.";
                    Alpine.store("toast").show("Basket cleared", "success");
                } else {
                    Alpine.store("toast").show(
                        result.data?.message || result.error || "Failed to clear basket",
                        "danger"
                    );
                }
            } catch (error) {
                console.error("Clear basket error:", error);
                Alpine.store("toast").show("An error occurred", "danger");
            } finally {
                this.isClearing = false;
            }
        },

        async applyDiscountCode() {
            const api = getApi();
            const code = (this.discountCodeInput || "").trim();
            if (!api?.basket?.applyDiscount || !code || this.isApplyingDiscount) return;

            this.isApplyingDiscount = true;
            this.discountMessage = "";
            this.discountMessageType = "info";
            try {
                const result = await api.basket.applyDiscount(code);
                const data = result.data;
                if (result.success && data?.success) {
                    const warnings = Array.isArray(data.warnings) ? data.warnings.filter(Boolean) : [];
                    const returnedDiscounts = data.basket?.appliedDiscounts || [];
                    const codeMatched = returnedDiscounts.some(
                        (d) => d.code && d.code.toLowerCase() === code.toLowerCase()
                    );
                    await this.refreshBasket();
                    if (warnings.length > 0 && !codeMatched) {
                        this.discountMessage = warnings[0];
                        this.discountMessageType = "error";
                    } else if (!codeMatched && returnedDiscounts.length > 0) {
                        const tmpl = locStrings.discountCodeNotCombined ||
                            'Discount code "{0}" could not be applied with your current discounts.';
                        this.discountMessage = tmpl.replace("{0}", code.toUpperCase());
                        this.discountMessageType = "error";
                    } else {
                        const tmpl = locStrings.discountCodeApplied || 'Discount code "{0}" applied.';
                        this.discountMessage = warnings.length > 0
                            ? `${tmpl.replace("{0}", code.toUpperCase())} ${warnings[0]}`
                            : tmpl.replace("{0}", code.toUpperCase());
                        this.discountMessageType = "success";
                        this.discountCodeInput = "";
                        this.liveMessage = this.discountMessage;
                    }
                } else {
                    this.discountMessage = data?.message || result.error || locStrings.discountInvalid || "Invalid or inapplicable discount code.";
                    this.discountMessageType = "error";
                }
            } catch (error) {
                console.error("Apply discount error:", error);
                this.discountMessage = locStrings.discountInvalid || "Invalid or inapplicable discount code.";
                this.discountMessageType = "error";
            } finally {
                this.isApplyingDiscount = false;
            }
        },

        async removeDiscount(disc) {
            const api = getApi();
            if (!api?.basket?.removeDiscount || !disc?.id || disc.isAutomatic || this.removingDiscountId) return;

            this.removingDiscountId = disc.id;
            this.discountMessage = "";
            this.discountMessageType = "info";
            try {
                const result = await api.basket.removeDiscount(disc.id);
                if (result.success && result.data?.success !== false) {
                    await this.refreshBasket();
                    this.discountMessage = locStrings.discountRemoved || "Discount removed.";
                    this.discountMessageType = "success";
                    this.liveMessage = this.discountMessage;
                } else {
                    this.discountMessage = result.data?.message || result.error || locStrings.discountRemoveError || "Unable to remove discount.";
                    this.discountMessageType = "error";
                }
            } catch (error) {
                console.error("Remove discount error:", error);
                this.discountMessage = locStrings.discountRemoveError || "Unable to remove discount.";
                this.discountMessageType = "error";
            } finally {
                this.removingDiscountId = null;
            }
        },

        incrementQuantity(item) {
            this.updateQuantity(item.id, item.quantity + 1);
        },

        decrementQuantity(item) {
            this.updateQuantity(item.id, item.quantity - 1);
        },

        isSafeProductUrl(url) {
            return isSafeProductUrl(url);
        },

        getUpsellStyle(suggestion, elementKey) {
            return buildSanitizedUpsellStyle(suggestion?.displayStyles?.basket, elementKey);
        },

        async loadUpsells() {
            const api = getApi();
            if (!api) return;

            const countryCode = Alpine.store("country").code;
            if (!countryCode || this.isEmpty) {
                this.upsellSuggestions = [];
                return;
            }

            this.upsellsLoading = true;
            try {
                const result = await api.upsells.getSuggestions("Basket", {
                    countryCode,
                    regionCode: this.selectedRegion || undefined
                });
                if (result.success) {
                    this.upsellSuggestions = (result.data || []).filter(
                        (s) => (s.products && s.products.length > 0) || Boolean(s.message && s.message.trim())
                    );
                    this.trackUpsellImpressions();
                }
            } catch (error) {
                console.error("Failed to load upsell suggestions:", error);
            } finally {
                this.upsellsLoading = false;
            }
        },

        trackUpsellImpressions() {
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
                        displayLocation: 2
                    });
                }
            }

            if (events.length > 0) {
                api.upsells.recordEvents(events);
            }
        },

        trackUpsellClick(upsellRuleId, productId) {
            const api = getApi();
            if (!api) return;

            api.upsells.recordEvents([{
                upsellRuleId,
                eventType: "Click",
                productId,
                displayLocation: 2
            }]);
        }
    };
    });
}
