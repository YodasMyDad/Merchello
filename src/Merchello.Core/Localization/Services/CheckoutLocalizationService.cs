using System.Globalization;
using Merchello.Core.Localization.Services.Interfaces;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Localization.Services;

public class CheckoutLocalizationService(
    IDictionaryItemService? dictionaryItemService = null) : ICheckoutLocalizationService
{
    private static readonly Dictionary<string, string> EnglishDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["checkout.title"] = "Checkout",
        ["checkout.contact"] = "Contact",
        ["checkout.email"] = "Email address",
        ["checkout.delivery"] = "Delivery",
        ["checkout.shippingAddress"] = "Shipping address",
        ["checkout.billingAddress"] = "Billing address",
        ["checkout.sameAsShipping"] = "Same as shipping address",
        ["checkout.shippingMethod"] = "Shipping method",
        ["checkout.payment"] = "Payment",
        ["checkout.orderSummary"] = "Order summary",
        ["checkout.subtotal"] = "Subtotal",
        ["checkout.discount"] = "Discount",
        ["checkout.shipping"] = "Shipping",
        ["checkout.tax"] = "Tax",
        ["checkout.taxIncluded"] = "Including tax",
        ["checkout.total"] = "Total",
        ["checkout.remainingDue"] = "Remaining due",
        ["checkout.dueToday"] = "Due today",
        ["checkout.discountCode"] = "Discount or gift card code",
        ["checkout.apply"] = "Apply",
        ["checkout.payNow"] = "Pay now",
        ["checkout.completeOrder"] = "Complete order",
        ["checkout.orderConfirmed"] = "Order confirmed",
        ["checkout.hideOrderSummary"] = "Hide order summary",
        ["checkout.showOrderSummary"] = "Show order summary",
        ["checkout.free"] = "FREE",
        ["checkout.enterShippingAddress"] = "Enter shipping address",
        ["checkout.paymentFee"] = "Payment fee",
        ["checkout.estimatedTax"] = "Estimated tax",
        ["checkout.giftCards"] = "Gift cards",
        ["checkout.applying"] = "Applying...",
        ["checkout.processing"] = "Processing...",
        ["checkout.processingPayment"] = "Processing payment...",
        ["checkout.emptyBasketTitle"] = "Your basket is empty",
        ["checkout.emptyBasketMessage"] = "Add items to your basket before checking out.",
        ["checkout.returnToStore"] = "Return to store",
        ["checkout.expressCheckout"] = "Express checkout",
        ["checkout.instantDigitalDelivery"] = "Instant digital delivery",
        ["checkout.noShippingRequired"] = "No shipping required",
        ["checkout.useSavedAddress"] = "Use a saved address",
        ["checkout.selectSavedAddress"] = "Select a saved address...",
        ["checkout.incTax"] = "inc. tax",
        ["checkout.store"] = "Store",
        ["cart.title"] = "Your cart",
        ["cart.empty"] = "Your cart is empty",
        ["cart.checkout"] = "Proceed to checkout",
        ["account.title"] = "My account",
        ["account.orders"] = "Orders",
        ["account.addresses"] = "Addresses",
        ["account.profile"] = "Profile",
        ["account.reorder"] = "Reorder"
    };

    private static readonly Dictionary<string, Dictionary<string, string>> BuiltInTranslations =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["da"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["checkout.title"] = "Kasse",
                ["checkout.contact"] = "Kontakt",
                ["checkout.email"] = "E-mailadresse",
                ["checkout.delivery"] = "Levering",
                ["checkout.shippingAddress"] = "Leveringsadresse",
                ["checkout.billingAddress"] = "Faktureringsadresse",
                ["checkout.sameAsShipping"] = "Samme som leveringsadresse",
                ["checkout.shippingMethod"] = "Leveringsmetode",
                ["checkout.payment"] = "Betaling",
                ["checkout.orderSummary"] = "Ordreoversigt",
                ["checkout.subtotal"] = "Subtotal",
                ["checkout.discount"] = "Rabat",
                ["checkout.shipping"] = "Fragt",
                ["checkout.tax"] = "Moms",
                ["checkout.taxIncluded"] = "Inkl. moms",
                ["checkout.total"] = "Total",
                ["checkout.remainingDue"] = "Restbeløb",
                ["checkout.dueToday"] = "Forfalder i dag",
                ["checkout.discountCode"] = "Rabat- eller gavekortkode",
                ["checkout.apply"] = "Anvend",
                ["checkout.payNow"] = "Betal nu",
                ["checkout.completeOrder"] = "Gennemfør ordre",
                ["checkout.orderConfirmed"] = "Ordre bekræftet",
                ["cart.title"] = "Din kurv",
                ["cart.empty"] = "Din kurv er tom",
                ["cart.checkout"] = "Gå til kassen",
                ["account.title"] = "Min konto",
                ["account.orders"] = "Ordrer",
                ["account.addresses"] = "Adresser",
                ["account.profile"] = "Profil",
                ["account.reorder"] = "Genbestil"
            },
            ["de"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["checkout.title"] = "Kasse",
                ["checkout.contact"] = "Kontakt",
                ["checkout.email"] = "E-Mail-Adresse",
                ["checkout.delivery"] = "Lieferung",
                ["checkout.shippingAddress"] = "Lieferadresse",
                ["checkout.billingAddress"] = "Rechnungsadresse",
                ["checkout.sameAsShipping"] = "Wie Lieferadresse",
                ["checkout.shippingMethod"] = "Versandart",
                ["checkout.payment"] = "Zahlung",
                ["checkout.orderSummary"] = "Bestellübersicht",
                ["checkout.subtotal"] = "Zwischensumme",
                ["checkout.discount"] = "Rabatt",
                ["checkout.shipping"] = "Versand",
                ["checkout.tax"] = "MwSt.",
                ["checkout.taxIncluded"] = "Inkl. MwSt.",
                ["checkout.total"] = "Gesamtsumme",
                ["checkout.remainingDue"] = "Restbetrag",
                ["checkout.dueToday"] = "Heute fällig",
                ["checkout.discountCode"] = "Rabatt- oder Gutscheincode",
                ["checkout.apply"] = "Anwenden",
                ["checkout.payNow"] = "Jetzt bezahlen",
                ["checkout.completeOrder"] = "Bestellung abschließen",
                ["checkout.orderConfirmed"] = "Bestellung bestätigt",
                ["cart.title"] = "Warenkorb",
                ["cart.empty"] = "Ihr Warenkorb ist leer",
                ["cart.checkout"] = "Zur Kasse",
                ["account.title"] = "Mein Konto",
                ["account.orders"] = "Bestellungen",
                ["account.addresses"] = "Adressen",
                ["account.profile"] = "Profil",
                ["account.reorder"] = "Erneut bestellen"
            },
            ["nl"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["checkout.title"] = "Afrekenen",
                ["checkout.contact"] = "Contact",
                ["checkout.email"] = "E-mailadres",
                ["checkout.delivery"] = "Bezorging",
                ["checkout.shippingAddress"] = "Verzendadres",
                ["checkout.billingAddress"] = "Factuuradres",
                ["checkout.sameAsShipping"] = "Zelfde als verzendadres",
                ["checkout.shippingMethod"] = "Verzendmethode",
                ["checkout.payment"] = "Betaling",
                ["checkout.orderSummary"] = "Besteloverzicht",
                ["checkout.subtotal"] = "Subtotaal",
                ["checkout.discount"] = "Korting",
                ["checkout.shipping"] = "Verzending",
                ["checkout.tax"] = "Btw",
                ["checkout.taxIncluded"] = "Incl. btw",
                ["checkout.total"] = "Totaal",
                ["checkout.remainingDue"] = "Resterend bedrag",
                ["checkout.dueToday"] = "Vandaag te betalen",
                ["checkout.discountCode"] = "Kortings- of cadeauboncode",
                ["checkout.apply"] = "Toepassen",
                ["checkout.payNow"] = "Nu betalen",
                ["checkout.completeOrder"] = "Bestelling afronden",
                ["checkout.orderConfirmed"] = "Bestelling bevestigd",
                ["cart.title"] = "Winkelwagen",
                ["cart.empty"] = "Je winkelwagen is leeg",
                ["cart.checkout"] = "Naar afrekenen",
                ["account.title"] = "Mijn account",
                ["account.orders"] = "Bestellingen",
                ["account.addresses"] = "Adressen",
                ["account.profile"] = "Profiel",
                ["account.reorder"] = "Opnieuw bestellen"
            },
            ["fr"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["checkout.title"] = "Commande",
                ["checkout.contact"] = "Contact",
                ["checkout.email"] = "Adresse e-mail",
                ["checkout.delivery"] = "Livraison",
                ["checkout.shippingAddress"] = "Adresse de livraison",
                ["checkout.billingAddress"] = "Adresse de facturation",
                ["checkout.sameAsShipping"] = "Identique à l'adresse de livraison",
                ["checkout.shippingMethod"] = "Mode de livraison",
                ["checkout.payment"] = "Paiement",
                ["checkout.orderSummary"] = "Récapitulatif",
                ["checkout.subtotal"] = "Sous-total",
                ["checkout.discount"] = "Remise",
                ["checkout.shipping"] = "Livraison",
                ["checkout.tax"] = "TVA",
                ["checkout.taxIncluded"] = "TVA incluse",
                ["checkout.total"] = "Total",
                ["checkout.remainingDue"] = "Reste à payer",
                ["checkout.dueToday"] = "Dû aujourd'hui",
                ["checkout.discountCode"] = "Code promo ou carte cadeau",
                ["checkout.apply"] = "Appliquer",
                ["checkout.payNow"] = "Payer maintenant",
                ["checkout.completeOrder"] = "Confirmer la commande",
                ["checkout.orderConfirmed"] = "Commande confirmée",
                ["cart.title"] = "Votre panier",
                ["cart.empty"] = "Votre panier est vide",
                ["cart.checkout"] = "Passer la commande",
                ["account.title"] = "Mon compte",
                ["account.orders"] = "Commandes",
                ["account.addresses"] = "Adresses",
                ["account.profile"] = "Profil",
                ["account.reorder"] = "Commander à nouveau"
            },
            ["es"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["checkout.title"] = "Finalizar compra",
                ["checkout.contact"] = "Contacto",
                ["checkout.email"] = "Correo electrónico",
                ["checkout.delivery"] = "Entrega",
                ["checkout.shippingAddress"] = "Dirección de envío",
                ["checkout.billingAddress"] = "Dirección de facturación",
                ["checkout.sameAsShipping"] = "Igual que la dirección de envío",
                ["checkout.shippingMethod"] = "Método de envío",
                ["checkout.payment"] = "Pago",
                ["checkout.orderSummary"] = "Resumen del pedido",
                ["checkout.subtotal"] = "Subtotal",
                ["checkout.discount"] = "Descuento",
                ["checkout.shipping"] = "Envío",
                ["checkout.tax"] = "Impuestos",
                ["checkout.taxIncluded"] = "Impuestos incluidos",
                ["checkout.total"] = "Total",
                ["checkout.remainingDue"] = "Importe restante",
                ["checkout.dueToday"] = "A pagar hoy",
                ["checkout.discountCode"] = "Código de descuento o tarjeta regalo",
                ["checkout.apply"] = "Aplicar",
                ["checkout.payNow"] = "Pagar ahora",
                ["checkout.completeOrder"] = "Completar pedido",
                ["checkout.orderConfirmed"] = "Pedido confirmado",
                ["cart.title"] = "Tu carrito",
                ["cart.empty"] = "Tu carrito está vacío",
                ["cart.checkout"] = "Ir al pago",
                ["account.title"] = "Mi cuenta",
                ["account.orders"] = "Pedidos",
                ["account.addresses"] = "Direcciones",
                ["account.profile"] = "Perfil",
                ["account.reorder"] = "Volver a pedir"
            }
        };

    public async Task<Dictionary<string, string>> GetLocalizedStringsAsync(
        string? culture = null,
        CancellationToken ct = default)
    {
        var effectiveCulture = string.IsNullOrWhiteSpace(culture)
            ? CultureInfo.CurrentUICulture.Name
            : culture.Trim();
        var lang = effectiveCulture.Split('-')[0].ToLowerInvariant();

        var bundle = new Dictionary<string, string>(EnglishDefaults, StringComparer.OrdinalIgnoreCase);

        if (BuiltInTranslations.TryGetValue(lang, out var langDict))
        {
            foreach (var kvp in langDict)
            {
                bundle[kvp.Key] = kvp.Value;
            }
        }

        // Overlay any merchant-customized Umbraco Dictionary entries under "Merchello.*"
        if (dictionaryItemService != null)
        {
            try
            {
                var items = await dictionaryItemService.GetAtRootAsync();
                var merchelloRoot = items.FirstOrDefault(i =>
                    string.Equals(i.ItemKey, "Merchello", StringComparison.OrdinalIgnoreCase));
                if (merchelloRoot != null)
                {
                    var descendants = await dictionaryItemService.GetDescendantsAsync(merchelloRoot.Key);
                    foreach (var item in descendants)
                    {
                        var translation = item.Translations.FirstOrDefault(t =>
                                string.Equals(t.LanguageIsoCode, effectiveCulture, StringComparison.OrdinalIgnoreCase))
                            ?? item.Translations.FirstOrDefault(t =>
                                t.LanguageIsoCode.StartsWith(lang + "-", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(t.LanguageIsoCode, lang, StringComparison.OrdinalIgnoreCase));

                        if (translation != null && !string.IsNullOrWhiteSpace(translation.Value))
                        {
                            var normalizedKey = item.ItemKey.StartsWith("Merchello.", StringComparison.OrdinalIgnoreCase)
                                ? item.ItemKey["Merchello.".Length..]
                                : item.ItemKey;
                            bundle[normalizedKey] = translation.Value;
                        }
                    }
                }
            }
            catch
            {
                // Graceful fallback to built-in translations when dictionary lookup is unavailable.
            }
        }

        return bundle;
    }
}
