// Post-purchase upsell flow for integrated checkout
(() => {
    const root = document.querySelector('[data-post-purchase]');
    if (!root) return;

    const invoiceId = root.dataset.invoiceId;
    const confirmationUrl = root.dataset.confirmationUrl || `/checkout/confirmation/${invoiceId}`;

    const contentEl = root.querySelector('[data-post-purchase-content]');
    const cardEl = root.querySelector('[data-post-purchase-card]');
    const timerEl = root.querySelector('[data-post-purchase-timer]');
    const subtitleEl = root.querySelector('[data-post-purchase-subtitle]');
    const skipButton = root.querySelector('[data-post-purchase-skip]');

    if (!invoiceId || !contentEl || !skipButton) return;

    const analytics = window.MerchelloCheckout;
    const SAFE_COLOR_REGEX = /^(?:#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})|rgba?\(\s*\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|hsla?\(\s*\d{1,3}(?:deg|rad|grad|turn)?(?:\s*,\s*|\s+)\d{1,3}%(?:\s*,\s*|\s+)\d{1,3}%(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|transparent|[a-zA-Z]{3,24})$/;
    const ALLOWED_BORDER_STYLES = new Set(['none', 'solid', 'dashed', 'dotted', 'double']);

    const localizedStrings = (() => {
        const scriptId = root.dataset.localizationScriptId || 'post-purchase-localization';
        const scriptEl = document.getElementById(scriptId);
        if (!scriptEl || !scriptEl.textContent) return {};
        try {
            const parsed = JSON.parse(scriptEl.textContent);
            return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? parsed : {};
        } catch {
            return {};
        }
    })();

    function t(key, fallback, ...args) {
        const raw = localizedStrings[key];
        let text = typeof raw === 'string' && raw.trim().length > 0 ? raw : fallback;
        for (let i = 0; i < args.length; i++) {
            text = text.split(`{${i}}`).join(String(args[i]));
        }
        return text;
    }

    function createSelectChevronIcon() {
        const svgNs = 'http://www.w3.org/2000/svg';
        const svg = document.createElementNS(svgNs, 'svg');
        svg.setAttribute('class', 'checkout-select-chevron');
        svg.setAttribute('viewBox', '0 0 20 20');
        svg.setAttribute('fill', 'none');
        svg.setAttribute('stroke', 'currentColor');
        svg.setAttribute('aria-hidden', 'true');
        const path = document.createElementNS(svgNs, 'path');
        path.setAttribute('stroke-linecap', 'round');
        path.setAttribute('stroke-linejoin', 'round');
        path.setAttribute('stroke-width', '1.75');
        path.setAttribute('d', 'M6 8l4 4 4-4');
        svg.appendChild(path);
        return svg;
    }

    function buildHeaders(extra) {
        const headers = Object.assign({}, extra || {});
        const hasCsrfHeader = Object.keys(headers).some(
            (key) => key.toLowerCase() === 'x-requested-with' || key.toLowerCase() === 'x-merchello-csrf'
        );
        if (!hasCsrfHeader) {
            headers['X-Requested-With'] = 'fetch';
        }
        const storeKey = (window.MerchelloPayment && window.MerchelloPayment.storeKey)
            || document.querySelector('meta[name="merchello-store"]')?.getAttribute('content')
            || '';
        if (storeKey && !headers['X-Merchello-Store']) {
            headers['X-Merchello-Store'] = storeKey;
        }
        return headers;
    }

    let savedMethod = null;
    let timeRemainingSeconds = 0;
    let deadlineMs = 0;
    let timerId = null;
    let isSkipping = false;
    let isAdding = false;
    let pendingExpiredRedirect = false;
    let isPaymentPending = false;
    const trackedImpressions = new Set();

    skipButton.addEventListener('click', () => skipAndRedirect('skip'));

    document.addEventListener('visibilitychange', () => {
        if (document.visibilityState === 'visible' && deadlineMs > 0) {
            syncTimerFromDeadline();
        }
    });

    void loadUpsells();

    function getSuggestionSurfaceStyle(suggestion) {
        const styles = suggestion?.displayStyles;
        if (!styles || typeof styles !== 'object') {
            return null;
        }

        return styles.postPurchase || styles.confirmation || null;
    }

    function getElementStyle(surfaceStyle, elementKey) {
        if (!surfaceStyle || typeof surfaceStyle !== 'object' || !elementKey) {
            return null;
        }

        const elementStyle = surfaceStyle[elementKey];
        return elementStyle && typeof elementStyle === 'object' ? elementStyle : null;
    }

    function sanitizeColor(value) {
        if (typeof value !== 'string') return null;
        const trimmed = value.trim();
        return SAFE_COLOR_REGEX.test(trimmed) ? trimmed : null;
    }

    function sanitizeBorderStyle(value) {
        if (typeof value !== 'string') return null;
        const trimmed = value.trim().toLowerCase();
        return ALLOWED_BORDER_STYLES.has(trimmed) ? trimmed : null;
    }

    function clampPx(value, max) {
        const num = Number(value);
        if (!Number.isFinite(num)) return null;
        return Math.min(max, Math.max(0, Math.round(num)));
    }

    function applyElementStyle(element, elementStyle) {
        if (!element || !elementStyle || typeof elementStyle !== 'object') {
            return;
        }

        const textColor = sanitizeColor(elementStyle.textColor);
        const backgroundColor = sanitizeColor(elementStyle.backgroundColor);
        const borderColor = sanitizeColor(elementStyle.borderColor);
        const borderStyle = sanitizeBorderStyle(elementStyle.borderStyle);
        const borderWidth = elementStyle.borderWidth != null ? clampPx(elementStyle.borderWidth, 12) : null;
        const borderRadius = elementStyle.borderRadius != null ? clampPx(elementStyle.borderRadius, 64) : null;

        if (textColor) {
            element.style.color = textColor;
        }

        if (backgroundColor) {
            element.style.backgroundColor = backgroundColor;
        }

        if (borderColor) {
            element.style.borderColor = borderColor;
        }

        if (borderStyle) {
            element.style.borderStyle = borderStyle;
        } else if (borderColor || borderWidth !== null) {
            element.style.borderStyle = 'solid';
        }

        if (borderWidth !== null) {
            element.style.borderWidth = `${borderWidth}px`;
        }

        if (borderRadius !== null) {
            element.style.borderRadius = `${borderRadius}px`;
        }
    }

    function recordUpsellEvents(events) {
        if (!Array.isArray(events) || events.length === 0) return;
        fetch('/api/merchello/storefront/upsells/events', {
            method: 'POST',
            headers: buildHeaders({ 'Content-Type': 'application/json' }),
            body: JSON.stringify({ events })
        }).catch(() => {});
    }

    async function loadUpsells() {
        try {
            const response = await fetch(`/api/merchello/checkout/post-purchase/${invoiceId}`, {
                headers: buildHeaders()
            });

            if (!response.ok) {
                showMessageOnly(
                    t('checkout.postPurchaseNoOffers', 'No post-purchase offers available.'),
                    t('checkout.postPurchaseRedirectNotice', 'We will take you to your order confirmation.'));
                emitEvent('checkout:post_purchase_error', {
                    invoice_id: invoiceId,
                    error_type: 'not_found'
                });
                await skipAndRedirect('not-found');
                return;
            }

            const data = await safeReadJson(response);
            if (!data) {
                showMessageOnly(
                    t('checkout.postPurchaseLoadError', 'Unable to load offers.'),
                    t('checkout.postPurchaseRedirectNotice', 'We will take you to your order confirmation.'));
                emitEvent('checkout:post_purchase_error', {
                    invoice_id: invoiceId,
                    error_type: 'invalid_response'
                });
                await skipAndRedirect('invalid-response');
                return;
            }

            const rawRemaining = Math.max(0, Number(data.timeRemainingSeconds || 0));
            if (data.windowExpired || rawRemaining <= 0) {
                showMessageOnly(
                    t('checkout.postPurchaseExpired', 'Your post-purchase window has expired.'),
                    t('checkout.postPurchaseRedirectNotice', 'We will take you to your order confirmation.'));
                await skipAndRedirect('expired');
                return;
            }

            savedMethod = data.savedPaymentMethod || null;
            timeRemainingSeconds = rawRemaining;

            updateSavedMethodText();
            startTimer(timeRemainingSeconds);
            const suggestions = data.suggestions || [];
            if (suggestions.length > 0) {
                const firstSurfaceStyle = getSuggestionSurfaceStyle(suggestions[0]);
                applyElementStyle(skipButton, getElementStyle(firstSurfaceStyle, 'secondaryButton'));
            }
            renderSuggestions(suggestions);

            emitEvent('checkout:post_purchase_view', {
                invoice_id: invoiceId,
                suggestion_count: suggestions.length,
                product_count: suggestions.reduce((sum, s) => sum + ((s.products || []).length), 0),
                time_remaining_seconds: timeRemainingSeconds
            });
        } catch (error) {
            console.error('Failed to load post-purchase upsells:', error);
            showMessageOnly(
                t('checkout.postPurchaseLoadError', 'Unable to load offers.'),
                t('checkout.postPurchaseRedirectNotice', 'We will take you to your order confirmation.'));
            emitEvent('checkout:post_purchase_error', {
                invoice_id: invoiceId,
                error_type: 'network_error'
            });
            await skipAndRedirect('error');
        }
    }

    function updateSavedMethodText() {
        if (!cardEl) return;

        if (!savedMethod) {
            cardEl.textContent = t('checkout.postPurchaseSavedMethodUnavailable', 'Saved payment method not available.');
            return;
        }

        const brand = savedMethod.cardBrand || t('checkout.postPurchaseCardFallback', 'Card');
        const last4 = savedMethod.last4 ? t('checkout.postPurchaseCardEnding', 'ending {0}', savedMethod.last4) : '';
        const expiry = savedMethod.expiryFormatted ? t('checkout.postPurchaseCardExp', 'exp {0}', savedMethod.expiryFormatted) : '';
        const label = savedMethod.displayLabel || [brand, last4].filter(Boolean).join(' ');
        const details = [label, expiry].filter(Boolean).join(' ');

        if (savedMethod.isExpired) {
            cardEl.textContent = t('checkout.postPurchaseMethodExpired', 'Saved payment method {0} is expired.', details);
        } else {
            cardEl.textContent = t('checkout.postPurchaseWillCharge', 'We will charge {0}.', details);
        }
    }

    function syncTimerFromDeadline() {
        if (deadlineMs <= 0) return;
        timeRemainingSeconds = Math.max(0, Math.ceil((deadlineMs - Date.now()) / 1000));
        updateTimerText(timeRemainingSeconds);

        if (timeRemainingSeconds <= 0) {
            if (timerId) {
                clearInterval(timerId);
                timerId = null;
            }
            deadlineMs = 0;
            if (isAdding) {
                pendingExpiredRedirect = true;
            } else {
                void skipAndRedirect('timer');
            }
        }
    }

    function startTimer(seconds) {
        if (!timerEl) return;

        if (timerId) {
            clearInterval(timerId);
            timerId = null;
        }

        timeRemainingSeconds = Math.max(0, Math.ceil(seconds));
        updateTimerText(timeRemainingSeconds);

        if (timeRemainingSeconds <= 0) {
            void skipAndRedirect('expired');
            return;
        }

        deadlineMs = Date.now() + timeRemainingSeconds * 1000;
        timerId = setInterval(syncTimerFromDeadline, 1000);
    }

    function updateTimerText(seconds) {
        if (!timerEl) return;

        if (seconds <= 0) {
            timerEl.textContent = t('checkout.redirectingToConfirmation', 'Redirecting to your order confirmation...');
            return;
        }

        const minutes = Math.floor(seconds / 60);
        const remainder = seconds % 60;
        const formatted = `${minutes}:${remainder.toString().padStart(2, '0')}`;
        timerEl.textContent = t('checkout.postPurchaseAutoRedirectsIn', 'Auto-redirects in {0}', formatted);
    }

    function renderSuggestions(suggestions) {
        if (!contentEl) return;

        contentEl.replaceChildren();

        if (suggestions.length === 0) {
            showMessageOnly(
                t('checkout.postPurchaseNoOffers', 'No post-purchase offers available.'),
                t('checkout.postPurchaseRedirectNotice', 'We will take you to your order confirmation.'));
            void skipAndRedirect('empty');
            return;
        }

        const impressionEvents = [];

        suggestions.forEach((suggestion) => {
            const surfaceStyle = getSuggestionSurfaceStyle(suggestion);
            const groupEl = document.createElement('section');
            groupEl.className = 'space-y-3';
            applyElementStyle(groupEl, getElementStyle(surfaceStyle, 'container'));

            const heading = document.createElement('h2');
            heading.className = 'font-heading text-xl font-semibold text-gray-900';
            heading.textContent = suggestion.heading || t('checkout.recommendedForYou', 'Recommended for you');
            applyElementStyle(heading, getElementStyle(surfaceStyle, 'heading'));
            groupEl.appendChild(heading);

            if (suggestion.message) {
                const message = document.createElement('p');
                message.className = 'text-gray-600';
                message.textContent = suggestion.message;
                applyElementStyle(message, getElementStyle(surfaceStyle, 'message'));
                groupEl.appendChild(message);
            }

            if (!suggestion.products || suggestion.products.length === 0) {
                const info = document.createElement('div');
                info.className = 'bg-blue-50 border border-blue-200 rounded-lg p-4 text-blue-800';
                info.textContent = t('checkout.postPurchaseNoSpecificProducts', 'This offer does not include specific products.');
                applyElementStyle(info, getElementStyle(surfaceStyle, 'productCard'));
                groupEl.appendChild(info);
                contentEl.appendChild(groupEl);
                return;
            }

            const grid = document.createElement('div');
            grid.className = 'grid grid-cols-1 sm:grid-cols-2 md:grid-cols-3 gap-4';

            suggestion.products.forEach((product) => {
                const card = createProductCard(product, suggestion.upsellRuleId, surfaceStyle);
                grid.appendChild(card);

                const impKey = `${suggestion.upsellRuleId}:${product.productId}`;
                if (!trackedImpressions.has(impKey)) {
                    trackedImpressions.add(impKey);
                    impressionEvents.push({
                        upsellRuleId: suggestion.upsellRuleId,
                        productId: product.productId,
                        eventType: 'Impression',
                        displayLocation: 16
                    });
                }
            });

            groupEl.appendChild(grid);
            contentEl.appendChild(groupEl);
        });

        if (impressionEvents.length > 0) {
            recordUpsellEvents(impressionEvents);
        }
    }

    function createProductCard(product, upsellRuleId, surfaceStyle) {
        const card = document.createElement('div');
        card.className = 'border border-gray-200 rounded-lg p-4 bg-surface flex flex-col gap-3 transition-all hover:bg-gray-50';
        applyElementStyle(card, getElementStyle(surfaceStyle, 'productCard'));

        const productFallbackName = t('checkout.postPurchaseProductFallback', 'Product');
        const image = document.createElement('div');
        image.className = 'w-full h-32 bg-gray-100 rounded-md overflow-hidden';
        if (product.imageUrl) {
            const img = document.createElement('img');
            img.src = product.imageUrl;
            img.alt = product.name || productFallbackName;
            img.className = 'w-full h-full object-cover';
            image.appendChild(img);
        }
        card.appendChild(image);

        const title = document.createElement('h3');
        title.className = 'font-medium text-gray-900';
        title.textContent = product.name || productFallbackName;
        applyElementStyle(title, getElementStyle(surfaceStyle, 'productName'));
        card.appendChild(title);

        const meta = document.createElement('div');
        meta.className = 'flex flex-wrap gap-2 text-xs';

        if (product.productTypeName) {
            meta.appendChild(createPill(product.productTypeName, 'bg-gray-100 text-gray-700', surfaceStyle));
        }

        if (product.onSale) {
            meta.appendChild(createPill(t('checkout.saleBadge', 'Sale'), 'bg-amber-100 text-amber-700', surfaceStyle));
        }

        if (product.priceIncludesTax) {
            meta.appendChild(createPill(t('checkout.taxIncluded', 'Including tax'), 'bg-green-100 text-green-700', surfaceStyle));
        }

        if (meta.children.length > 0) {
            card.appendChild(meta);
        }

        if (product.description) {
            const desc = document.createElement('p');
            desc.className = 'text-sm text-gray-600 leading-relaxed';
            desc.textContent = product.description;
            applyElementStyle(desc, getElementStyle(surfaceStyle, 'productDescription'));
            card.appendChild(desc);
        }

        const price = document.createElement('div');
        price.className = 'flex items-baseline gap-2';
        const priceText = document.createElement('span');
        priceText.className = 'text-lg font-semibold text-gray-900';
        priceText.textContent = product.formattedPrice || '';
        applyElementStyle(priceText, getElementStyle(surfaceStyle, 'productPrice'));
        price.appendChild(priceText);

        let previousEl = null;
        if (product.formattedPreviousPrice) {
            previousEl = document.createElement('span');
            previousEl.className = 'text-sm text-gray-500 line-through';
            previousEl.textContent = product.formattedPreviousPrice;
            price.appendChild(previousEl);
        }

        card.appendChild(price);

        const taxNote = document.createElement('p');
        taxNote.className = 'text-xs text-gray-500';
        if (product.priceIncludesTax && product.formattedTaxAmount) {
            taxNote.textContent = t('checkout.postPurchaseIncludesTaxAmount', 'Includes {0} tax', product.formattedTaxAmount);
        } else if (!product.priceIncludesTax && product.formattedTaxAmount) {
            taxNote.textContent = t('checkout.postPurchasePlusTaxAmount', 'Plus {0} tax', product.formattedTaxAmount);
        } else if (!product.priceIncludesTax) {
            taxNote.textContent = t('checkout.postPurchasePlusApplicableTax', 'Plus applicable tax & shipping');
        }
        if (taxNote.textContent) {
            card.appendChild(taxNote);
        }

        // Exact cost breakdown populated by /preview BEFORE customer clicks Add
        const breakdownEl = document.createElement('div');
        breakdownEl.className = 'rounded-md bg-gray-50 border border-gray-200 p-2.5 text-xs text-gray-700 space-y-1 hidden';
        card.appendChild(breakdownEl);

        let selectedVariantId = null;
        let variantSelect = null;
        let latestPreview = null;
        let previewRequestId = 0;
        let isLoadingTotal = false;

        const status = document.createElement('div');
        status.className = 'text-sm text-gray-600';
        status.setAttribute('role', 'status');
        status.setAttribute('aria-live', 'polite');
        const statusStyle = getElementStyle(surfaceStyle, 'statusText');
        applyElementStyle(status, statusStyle);

        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'checkout-button-primary w-full';
        button.textContent = product.availableForPurchase
            ? t('checkout.addToOrder', 'Add to order')
            : t('checkout.unavailable', 'Unavailable');
        button.disabled = !product.availableForPurchase;
        applyElementStyle(button, getElementStyle(surfaceStyle, 'button'));

        const refreshPreview = async (targetProductId, isRequested = false) => {
            if (!targetProductId || !product.availableForPurchase) {
                latestPreview = null;
                breakdownEl.classList.add('hidden');
                breakdownEl.replaceChildren();
                toggleButtonState(button, product, selectedVariantId, null);
                return;
            }

            const reqId = ++previewRequestId;
            breakdownEl.classList.remove('hidden');
            breakdownEl.replaceChildren();
            const loadingLine = document.createElement('p');
            loadingLine.className = 'text-gray-500';
            loadingLine.textContent = t('checkout.postPurchaseCalculatingTotal', 'Calculating total...');
            breakdownEl.appendChild(loadingLine);

            const preview = await postJson(
                `/api/merchello/checkout/post-purchase/${invoiceId}/preview`,
                { productId: targetProductId, quantity: 1 });

            if (reqId !== previewRequestId) return;

            if (!preview.ok || !preview.data) {
                latestPreview = null;
                breakdownEl.classList.add('hidden');
                breakdownEl.replaceChildren();
                if (isRequested) {
                    showUnavailable(preview.data?.unavailableReason || preview.error, targetProductId);
                } else {
                    setStatus(status, '', 'info', statusStyle);
                }
                toggleButtonState(button, product, selectedVariantId, null);
                return;
            }

            latestPreview = preview.data;
            renderPreviewBreakdown(breakdownEl, preview.data);

            if (!preview.data.isAvailable) {
                showUnavailable(preview.data.unavailableReason, isRequested ? targetProductId : null);
            } else if (button.dataset.added !== 'true') {
                setStatus(
                    status,
                    isRequested && preview.data.formattedTotal
                        ? `${t('checkout.postPurchaseTotalToCharge', 'Total to charge')}: ${preview.data.formattedTotal}`
                        : '',
                    'info',
                    statusStyle);
            }

            const hadFocus = document.activeElement === button;
            toggleButtonState(button, product, selectedVariantId, latestPreview);
            if (hadFocus && button.disabled) {
                // The button is off now: go on from the reason, not from the top of the page
                status.tabIndex = -1;
                status.focus();
            }
        };

        // Reports a failure only when the shopper asked for the total
        const showUnavailable = (message, requestedProductId) => {
            const reason = message || t('checkout.postPurchaseUnableToAdd', 'Unable to add this item.');
            setStatus(status, reason, 'error', statusStyle);
            if (requestedProductId) {
                emitEvent('checkout:post_purchase_error', {
                    invoice_id: invoiceId,
                    error_type: 'preview_failed',
                    product_id: requestedProductId,
                    message: reason
                });
            }
        };

        if (product.hasVariants && Array.isArray(product.variants) && product.variants.length > 0) {
            const selectWrapper = document.createElement('div');
            selectWrapper.className = 'checkout-select';
            const select = document.createElement('select');
            variantSelect = select;
            select.className = 'checkout-input-compact';
            select.setAttribute('aria-label', t('checkout.selectOptionFor', 'Select option for {0}', product.name || productFallbackName));
            applyElementStyle(select, getElementStyle(surfaceStyle, 'variantSelector'));
            const placeholder = document.createElement('option');
            placeholder.value = '';
            placeholder.textContent = t('checkout.selectOption', 'Select option');
            select.appendChild(placeholder);

            product.variants.forEach((variant) => {
                const option = document.createElement('option');
                option.value = variant.productId;
                option.disabled = variant.availableForPurchase === false;
                const priceSuffix = variant.formattedPrice ? ` - ${variant.formattedPrice}` : '';
                const stockSuffix = variant.availableForPurchase === false ? ` (${t('checkout.outOfStock', 'Out of stock')})` : '';
                option.textContent = `${variant.name}${priceSuffix}${stockSuffix}`;
                select.appendChild(option);
            });

            select.addEventListener('change', () => {
                if (isAdding || button.dataset.added === 'true') return;
                selectedVariantId = select.value || null;
                const chosenVariant = selectedVariantId
                    ? product.variants.find((v) => String(v.productId) === String(selectedVariantId))
                    : null;
                if (chosenVariant && chosenVariant.formattedPrice) {
                    priceText.textContent = chosenVariant.formattedPrice;
                    if (previousEl) {
                        previousEl.classList.toggle('hidden', chosenVariant.price !== product.price);
                    }
                } else {
                    priceText.textContent = product.formattedPrice || '';
                    if (previousEl) previousEl.classList.remove('hidden');
                }
                latestPreview = null;
                toggleButtonState(button, product, selectedVariantId, null);
                void refreshPreview(selectedVariantId);
            });

            selectWrapper.appendChild(select);
            selectWrapper.appendChild(createSelectChevronIcon());
            card.appendChild(selectWrapper);
        }

        card.appendChild(status);

        button.addEventListener('click', () => {
            if (isAdding || isSkipping || isPaymentPending || button.dataset.added === 'true') return;

            // A click never charges an amount that was not shown: show the total first. The button stays on, so it keeps the focus.
            if (!latestPreview?.isAvailable) {
                if (isLoadingTotal) return;
                isLoadingTotal = true;
                button.setAttribute('aria-disabled', 'true');
                setStatus(status, t('checkout.postPurchaseCalculatingTotal', 'Calculating total...'), 'info', statusStyle);
                void refreshPreview(selectedVariantId || product.productId, true).finally(() => {
                    isLoadingTotal = false;
                    button.removeAttribute('aria-disabled');
                });
                return;
            }

            void handleAdd(
                product,
                upsellRuleId,
                selectedVariantId,
                latestPreview,
                button,
                status,
                statusStyle,
                variantSelect,
                () => {
                    // The total can be another one by now: the next click shows it first
                    latestPreview = null;
                    breakdownEl.classList.add('hidden');
                    breakdownEl.replaceChildren();
                });
        });
        card.appendChild(button);

        toggleButtonState(button, product, selectedVariantId, null);

        // Prefetch preview immediately for non-variant products so exact total (shipping + tax) is shown BEFORE charging
        if (!product.hasVariants && product.availableForPurchase && product.productId) {
            void refreshPreview(product.productId);
        }

        return card;
    }

    function renderPreviewBreakdown(container, previewData) {
        container.replaceChildren();
        if (!previewData) {
            container.classList.add('hidden');
            return;
        }

        if (!previewData.isAvailable) {
            container.classList.add('hidden');
            return;
        }

        container.classList.remove('hidden');

        const addRow = (label, value, bold = false) => {
            const row = document.createElement('div');
            row.className = `flex items-center justify-between gap-2${bold ? ' font-semibold text-gray-900 pt-1 border-t border-gray-200' : ''}`;
            const left = document.createElement('span');
            left.textContent = label;
            const right = document.createElement('span');
            right.textContent = value;
            row.appendChild(left);
            row.appendChild(right);
            container.appendChild(row);
        };

        if (previewData.formattedSubTotal) {
            addRow(t('checkout.postPurchaseItemLabel', 'Item'), previewData.formattedSubTotal);
        }

        if (Number(previewData.discountDelta || 0) > 0 && previewData.formattedDiscountDelta) {
            addRow(t('checkout.discount', 'Discount'), `-${previewData.formattedDiscountDelta}`);
        }

        const shippingDelta = Number(previewData.shippingDelta || 0);
        if (shippingDelta > 0 && previewData.formattedShippingDelta) {
            addRow(t('checkout.shipping', 'Shipping'), `+${previewData.formattedShippingDelta}`);
        } else {
            addRow(t('checkout.shipping', 'Shipping'), t('checkout.postPurchaseNoExtraShipping', 'No extra shipping'));
        }

        if (!previewData.priceIncludesTax && Number(previewData.taxAmount || 0) > 0 && previewData.formattedTaxAmount) {
            addRow(t('checkout.tax', 'Tax'), previewData.formattedTaxAmount);
        }

        if (previewData.formattedTotal) {
            addRow(t('checkout.postPurchaseTotalToCharge', 'Total to charge'), previewData.formattedTotal, true);
        }
    }

    function toggleButtonState(button, product, selectedVariantId, previewData) {
        if (!button) return;

        if (!product.availableForPurchase) {
            button.disabled = true;
            button.textContent = t('checkout.unavailable', 'Unavailable');
            return;
        }

        if (product.hasVariants && !selectedVariantId) {
            button.disabled = true;
            button.textContent = t('checkout.selectOption', 'Select option');
            return;
        }

        if (previewData?.canRetry) {
            button.disabled = false;
            button.textContent = t('checkout.tryAgain', 'Try again');
            return;
        }

        if (previewData && previewData.isAvailable === false) {
            button.disabled = true;
            button.textContent = t('checkout.unavailable', 'Unavailable');
            return;
        }

        button.disabled = false;
        button.textContent = previewData?.formattedTotal
            ? t('checkout.postPurchaseAddWithTotal', 'Add to order — {0}', previewData.formattedTotal)
            : t('checkout.addToOrder', 'Add to order');
    }

    async function handleAdd(
        product,
        upsellRuleId,
        selectedVariantId,
        previewData,
        button,
        statusEl,
        statusStyle,
        variantSelect,
        forgetTotal
    ) {
        if (isAdding || isSkipping || isPaymentPending || button.dataset.added === 'true') {
            return;
        }

        if (!savedMethod || savedMethod.isExpired) {
            setStatus(statusEl, t('checkout.postPurchaseSavedMethodUnavailable', 'Saved payment method not available.'), 'error', statusStyle);
            emitEvent('checkout:post_purchase_error', {
                invoice_id: invoiceId,
                error_type: 'saved_method_unavailable'
            });
            return;
        }

        const productId = selectedVariantId || product.productId;
        if (!productId) {
            setStatus(statusEl, t('checkout.postPurchaseSelectOptionRequired', 'Select an option to continue.'), 'error', statusStyle);
            emitEvent('checkout:post_purchase_error', {
                invoice_id: invoiceId,
                error_type: 'variant_required',
                product_id: product.productId
            });
            return;
        }

        recordUpsellEvents([{
            upsellRuleId,
            productId,
            eventType: 'Click',
            displayLocation: 16
        }]);

        const hadFocus = document.activeElement === button;
        isAdding = true;
        button.disabled = true;
        skipButton.disabled = true;
        if (variantSelect) variantSelect.disabled = true;
        button.textContent = t('checkout.adding', 'Adding...');

        let wasAdded = false;
        try {
            const amountLabel = previewData.formattedTotal || previewData.formattedSubTotal || '';
            setStatus(
                statusEl,
                amountLabel
                    ? t('checkout.postPurchaseChargingAmount', 'Charging {0}...', amountLabel)
                    : t('checkout.postPurchaseCharging', 'Charging...'),
                'info',
                statusStyle);

            // Omit client-generated random idempotencyKey so the server uses its deterministic key
            // pp:{InvoiceId}:{RuleId}:{ProductId}:{Quantity}, protecting retries/double-clicks from double charges.
            const addResult = await postJson(
                `/api/merchello/checkout/post-purchase/${invoiceId}/add`,
                {
                    productId,
                    quantity: 1,
                    upsellRuleId,
                    savedPaymentMethodId: savedMethod.id,
                    shownTotal: previewData.total
                });

            // Not added yet, but not a failure either: the shopper must not pay for it again.
            if (addResult.data?.isPending === true) {
                showPaymentPending();
                emitEvent('checkout:post_purchase_pending', {
                    invoice_id: invoiceId,
                    upsell_rule_id: upsellRuleId,
                    product_id: productId,
                    transaction_id: addResult.data.paymentTransactionId
                });
                return;
            }

            if (!addResult.ok || !addResult.data) {
                const message = addResult.error || t('checkout.paymentFailedMessage', 'Payment failed.');
                setStatus(statusEl, message, 'error', statusStyle);
                emitEvent('checkout:post_purchase_error', {
                    invoice_id: invoiceId,
                    error_type: 'payment_failed',
                    product_id: productId,
                    message
                });
                forgetTotal();
                toggleButtonState(button, product, selectedVariantId, null);
                if (hadFocus && document.activeElement === document.body) button.focus();
                return;
            }

            wasAdded = true;
            button.dataset.added = 'true';
            const charged = addResult.data.formattedAmountCharged || amountLabel || t('checkout.added', 'Added');
            setStatus(statusEl, t('checkout.postPurchaseAddedRedirect', 'Added ({0}). Taking you to your order confirmation...', charged), 'success', statusStyle);
            button.textContent = t('checkout.added', 'Added');
            contentEl.querySelectorAll('button').forEach((btn) => {
                btn.disabled = true;
            });

            emitEvent('checkout:post_purchase_add', {
                invoice_id: invoiceId,
                upsell_rule_id: upsellRuleId,
                product_id: productId,
                transaction_id: addResult.data.paymentTransactionId,
                currency: previewData.currencyCode,
                value: addResult.data.amountCharged ?? previewData.total,
                tax: previewData.taxAmount,
                shipping: previewData.shippingDelta,
                items: [
                    {
                        item_id: product.sku || productId,
                        item_name: product.name,
                        item_variant: selectedVariantId ? resolveVariantName(product, selectedVariantId) : null,
                        price: previewData.unitPrice,
                        quantity: 1
                    }
                ]
            });

            if (timerId) {
                clearInterval(timerId);
                timerId = null;
            }
            deadlineMs = 0;
            window.setTimeout(() => {
                redirectToConfirmation();
            }, 800);
        } finally {
            isAdding = false;
            if (!wasAdded && !isSkipping) {
                skipButton.disabled = false;
            }
            if (variantSelect && !wasAdded) {
                variantSelect.disabled = false;
            }
            if (pendingExpiredRedirect && !wasAdded) {
                pendingExpiredRedirect = false;
                void skipAndRedirect('timer');
            }
        }
    }

    function redirectToConfirmation() {
        const checkoutBase = (window.MerchelloPayment && window.MerchelloPayment.checkoutBaseUrl) || '/checkout';
        const normalizedBase = checkoutBase.replace(/\/+$/, '') || '/checkout';
        const fallbackUrl = `${normalizedBase}/confirmation/${encodeURIComponent(invoiceId)}`;
        let safeTarget = fallbackUrl;
        try {
            const parsed = new URL(confirmationUrl, window.location.origin);
            const isSafeProtocol = parsed.protocol === 'https:' ||
                (parsed.protocol === 'http:' && parsed.origin === window.location.origin);
            const isSafePath = parsed.origin === window.location.origin &&
                (parsed.pathname === normalizedBase ||
                 parsed.pathname.startsWith(`${normalizedBase}/`) ||
                 parsed.pathname === '/checkout' ||
                 parsed.pathname.startsWith('/checkout/'));
            if (isSafeProtocol && isSafePath) {
                safeTarget = confirmationUrl;
            }
        } catch {
            safeTarget = fallbackUrl;
        }
        window.location.href = safeTarget;
    }

    async function skipAndRedirect(reason) {
        if (isSkipping) return;
        if (isPaymentPending) {
            // The server keeps the order on hold until the payment settles, so there is nothing to skip.
            skipButton.disabled = true;
            redirectToConfirmation();
            return;
        }
        if (isAdding) {
            pendingExpiredRedirect = true;
            return;
        }
        isSkipping = true;
        skipButton.disabled = true;

        if (timerId) {
            clearInterval(timerId);
            timerId = null;
        }
        deadlineMs = 0;

        emitEvent('checkout:post_purchase_skip', {
            invoice_id: invoiceId,
            reason,
            time_remaining_seconds: timeRemainingSeconds
        });

        try {
            await fetch(`/api/merchello/checkout/post-purchase/${invoiceId}/skip`, {
                method: 'POST',
                headers: buildHeaders({ 'Content-Type': 'application/json' })
            });
        } catch (error) {
            console.warn('Skip request failed:', error);
        } finally {
            redirectToConfirmation();
        }
    }

    function showPaymentPending() {
        isPaymentPending = true;
        pendingExpiredRedirect = false;
        if (timerId) {
            clearInterval(timerId);
            timerId = null;
        }
        deadlineMs = 0;
        if (timerEl) timerEl.textContent = '';
        if (cardEl) cardEl.textContent = savedMethod?.displayLabel || '';
        if (subtitleEl) subtitleEl.hidden = true;

        const panel = showMessageOnly(
            t('checkout.paymentProcessing', 'Payment Processing'),
            t(
                'checkout.postPurchasePaymentProcessing',
                'The payment for your extra item is still being processed. We will add the item to your order once it goes through. Please do not pay again.'));

        // The button the shopper pressed is gone, so move focus to the message that replaced it.
        panel.setAttribute('role', 'status');
        panel.tabIndex = -1;
        panel.focus();
    }

    function showMessageOnly(title, message) {
        contentEl.replaceChildren();

        const wrapper = document.createElement('div');
        wrapper.className = 'bg-blue-50 border border-blue-200 rounded-lg p-4';

        const heading = document.createElement('h2');
        heading.className = 'font-medium text-blue-800';
        heading.textContent = title;

        const body = document.createElement('p');
        body.className = 'text-sm text-blue-700 mt-1';
        body.textContent = message;

        wrapper.appendChild(heading);
        wrapper.appendChild(body);
        contentEl.appendChild(wrapper);
        return wrapper;
    }

    function setStatus(el, message, type, elementStyle) {
        if (!el) return;
        el.textContent = message || '';
        el.className = 'text-sm';

        switch (type) {
            case 'error':
                el.className += ' text-red-600';
                break;
            case 'success':
                el.className += ' text-green-600';
                break;
            default:
                el.className += ' text-gray-600';
                break;
        }

        applyElementStyle(el, elementStyle);
    }

    function createPill(text, classes, surfaceStyle) {
        const pill = document.createElement('span');
        pill.className = `inline-flex items-center rounded-full px-2 py-0.5 ${classes}`;
        pill.textContent = text;
        applyElementStyle(pill, getElementStyle(surfaceStyle, 'badge'));
        return pill;
    }

    function resolveVariantName(product, variantId) {
        if (!product || !Array.isArray(product.variants)) return null;
        const targetId = String(variantId);
        const variant = product.variants.find(v => String(v.productId) === targetId);
        return variant ? variant.name : null;
    }

    function emitEvent(eventName, payload) {
        if (!analytics || typeof analytics.emit !== 'function') return;
        analytics.emit(eventName, payload);
    }

    async function postJson(url, body) {
        try {
            const response = await fetch(url, {
                method: 'POST',
                headers: buildHeaders({ 'Content-Type': 'application/json' }),
                body: JSON.stringify(body)
            });

            if (response.status === 204) {
                return { ok: true, data: null };
            }

            const data = await safeReadJson(response);
            if (!response.ok) {
                const fallback = response.status >= 500
                    ? connectionLostMessage()
                    : t('checkout.postPurchaseRequestFailed', 'Request failed.');
                return { ok: false, error: extractErrorMessage(data, fallback), data };
            }

            return { ok: true, data };
        } catch {
            // The browser's own text ("Failed to fetch") says nothing to a shopper.
            return { ok: false, error: connectionLostMessage() };
        }
    }

    // The server never charges the same item twice.
    function connectionLostMessage() {
        return t(
            'checkout.postPurchaseConnectionLost',
            "We couldn't reach the shop. Please check your connection and try again. You won't be charged twice.");
    }

    function extractErrorMessage(data, fallback) {
        if (typeof data === 'string') {
            const trimmed = data.trim();
            return trimmed || fallback;
        }
        if (data && typeof data === 'object') {
            if (typeof data.errorMessage === 'string' && data.errorMessage.trim()) {
                return data.errorMessage.trim();
            }
            if (typeof data.detail === 'string' && data.detail.trim()) {
                return data.detail.trim();
            }
            if (data.errors && typeof data.errors === 'object') {
                for (const value of Object.values(data.errors)) {
                    if (Array.isArray(value)) {
                        const first = value.find((entry) => typeof entry === 'string' && entry.trim());
                        if (first) {
                            return first.trim();
                        }
                    } else if (typeof value === 'string' && value.trim()) {
                        return value.trim();
                    }
                }
            }
            if (typeof data.message === 'string' && data.message.trim()) {
                return data.message.trim();
            }
            if (typeof data.error === 'string' && data.error.trim()) {
                return data.error.trim();
            }
            if (typeof data.title === 'string' && data.title.trim()) {
                return data.title.trim();
            }
        }
        return fallback;
    }

    // The shop answers with JSON, or with a plain sentence when it refuses something (4xx). Anything else is the error
    // page of a server in between, which is not for shoppers.
    async function safeReadJson(response) {
        const contentType = (response.headers.get('content-type') || '').toLowerCase();
        if (!contentType.includes('application/json') && !contentType.includes('+json')) {
            const isRefusal = response.status >= 400 && response.status < 500 && contentType.includes('text/plain');
            return isRefusal ? (await response.text()) || null : null;
        }

        try {
            return await response.json();
        } catch {
            return null;
        }
    }
})();
