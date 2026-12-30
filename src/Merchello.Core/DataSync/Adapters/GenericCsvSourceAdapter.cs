using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Adapters;

public class GenericCsvSourceAdapter : IImportSourceAdapter
{
    public const string AdapterAlias = "generic-csv";

    private static readonly Dictionary<string, string[]> FieldSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Handle"] = ["handle", "slug", "urlslug", "productslug", "permalink", "producthandle", "handleurl"],
        ["Title"] = ["title", "name", "productname", "producttitle", "itemname"],
        ["BodyHtml"] = ["bodyhtml", "body", "description", "descriptionhtml", "longdescription", "productdescription", "content"],
        ["Vendor"] = ["vendor", "brand", "manufacturer", "supplier"],
        ["Type"] = ["type", "producttype", "categorytype"],
        ["Collection"] = ["collection", "collections", "categories", "category"],
        ["Tags"] = ["tags", "keywords", "labels"],
        ["Published"] = ["published", "ispublished", "active", "visible", "enabled"],
        ["Status"] = ["status", "state", "productstatus"],
        ["VariantSku"] = ["sku", "variantsku", "itemcode", "productcode", "partnumber"],
        ["VariantBarcode"] = ["barcode", "barcodes", "gtin", "ean", "ean13", "upc", "isbn", "variantbarcode", "variantbarcodes"],
        ["VariantPrice"] = ["price", "variantprice", "regularprice", "saleprice", "unitprice", "amount"],
        ["VariantCompareAtPrice"] = ["compareatprice", "variantcompareatprice", "msrp", "listprice", "wasprice", "originalprice"],
        ["CostPerItem"] = ["cost", "costperitem", "cogs", "unitcost", "wholesaleprice"],
        ["VariantTaxable"] = ["taxable", "varianttaxable", "istaxable", "chargetax"],
        ["VariantInventoryQty"] = ["qty", "quantity", "stock", "inventory", "stockquantity", "inventoryqty", "variantinventoryqty"],
        ["VariantGrams"] = ["weight", "grams", "variantgrams", "weightgrams"],
        ["ImageSrc"] = ["image", "imagesrc", "imageurl", "images", "photourl", "mainimage"],
        ["SeoTitle"] = ["seotitle", "metatitle", "pagetitle"],
        ["SeoDescription"] = ["seodescription", "metadescription"],

        // Inventory
        ["Sku"] = ["sku", "variantsku", "productsku", "itemcode"],
        ["Location"] = ["location", "warehouse", "warehousename", "storelocation"],
        ["Available"] = ["available", "availablestock", "availableqty", "qty", "stock"],
        ["OnHand"] = ["onhand", "onhandqty", "physicalstock", "totalstock"],
        ["Committed"] = ["committed", "reserved", "reservedstock"],
        ["HsCode"] = ["hscode", "harmonizedcode", "tariffcode"],

        // Customers
        ["ExternalId"] = ["customerid", "externalid", "userid", "id"],
        ["Email"] = ["email", "emailaddress", "customeremail", "mail"],
        ["FirstName"] = ["firstname", "fname", "givenname"],
        ["LastName"] = ["lastname", "lname", "surname", "familyname"],
        ["Phone"] = ["phone", "phonenumber", "telephone", "mobile", "tel"],
        ["AcceptsEmailMarketing"] = ["acceptsemailmarketing", "acceptsmarketing", "subscribed", "newsletter", "optin"],
        ["TaxExempt"] = ["taxexempt", "istaxexempt"],
        ["Notes"] = ["note", "notes", "comments", "memo"],
        ["AddressCompany"] = ["company", "companyname", "addresscompany", "defaultaddresscompany"],
        ["AddressOne"] = ["address1", "addressone", "street", "street1", "addressline1", "defaultaddressaddress1"],
        ["AddressTwo"] = ["address2", "addresstwo", "street2", "addressline2", "apt", "suite", "defaultaddressaddress2"],
        ["AddressCity"] = ["city", "town", "towncity", "addresscity", "defaultaddresscity"],
        ["AddressProvinceCode"] = ["state", "province", "region", "statecode", "provincecode", "defaultaddressprovincecode"],
        ["AddressCountryCode"] = ["country", "countrycode", "defaultaddresscountrycode"],
        ["AddressPostalCode"] = ["zip", "zipcode", "postal", "postalcode", "postcode", "defaultaddresszip"],

        // Orders
        ["OrderNumber"] = ["ordernumber", "orderno", "invoicenumber", "orderid", "name", "reference"],
        ["CreatedAt"] = ["createdat", "orderdate", "date", "datecreated", "purchasedat"],
        ["FinancialStatus"] = ["financialstatus", "paymentstatus", "paidstatus"],
        ["FulfillmentStatus"] = ["fulfillmentstatus", "shippingstatus", "deliverystatus"],
        ["Currency"] = ["currency", "currencycode", "iso"],
        ["ExchangeRate"] = ["exchangerate", "fxrate", "pricingexchangerate", "conversionrate", "currencyrate"],
        ["StoreCurrency"] = ["shopcurrency", "storecurrency", "basecurrency", "accountingcurrency"],
        ["StoreTotal"] = ["shoptotal", "storetotal", "basetotal", "totalinstorecurrency"],
        ["Subtotal"] = ["subtotal", "itemsubtotal"],
        ["Shipping"] = ["shipping", "shippingcost", "shippingtotal", "freight"],
        ["Taxes"] = ["tax", "taxes", "taxtotal", "vat"],
        ["TaxesIncluded"] = ["taxesincluded", "taxincluded", "vatincluded", "pricesincludetax", "pricesincludevat"],
        ["ShippingTaxesIncluded"] = ["shippingtaxesincluded", "shippingtaxincluded", "shippingincludestax"],
        ["Total"] = ["total", "ordertotal", "grandtotal"],
        ["DiscountCode"] = ["discountcode", "coupon", "couponcode", "promocode"],
        ["DiscountAmount"] = ["discount", "discountamount", "discounttotal"],
        ["RefundedAmount"] = ["refunded", "refundedamount", "refundtotal"],
        ["PaymentMethod"] = ["paymentmethod", "gateway", "paymentgateway"],
        ["LineitemName"] = ["lineitemname", "itemname", "productname", "item"],
        ["LineitemSku"] = ["lineitemsku", "itemsku", "sku"],
        ["LineitemQuantity"] = ["lineitemquantity", "quantity", "qty", "itemqty"],
        ["LineitemPrice"] = ["lineitemprice", "unitprice", "itemprice", "price"],
        ["TrackingNumber"] = ["trackingnumber", "tracking", "trackingno", "awb"],
        ["TrackingCompany"] = ["carrier", "courier", "trackingcompany", "shippingcarrier"],
        ["FulfillmentsJson"] = ["fulfillmentsjson", "shipmentsjson", "merchellofulfillmentsjson"],

        // Shipping
        ["OptionKey"] = ["optionkey", "optionid", "shippingoptionid", "shippingoptionkey"],
        ["OptionName"] = ["shippingoption", "optionname", "shippingmethod", "ratename", "methodname", "servicename"],
        ["ProfileName"] = ["profile", "profilename", "shippingprofile", "deliveryprofile"],
        ["ZoneName"] = ["zone", "zonename", "shippingzone"],
        ["CountryCode"] = ["countrycode", "country", "destinationcountry", "iso2"],
        ["RegionCode"] = ["regioncode", "statecode", "provincecode", "stateprovincecode", "state", "province", "region"],
        ["RateType"] = ["ratetype", "ruletype", "tiertype", "conditiontype"],
        ["Cost"] = ["rate", "cost", "shippingcost", "shippingrate", "price", "surcharge", "amount"],
        ["FixedCost"] = ["fixedcost", "fixedfallbackcost", "fallbackcost"],
        ["RateMode"] = ["ratemode", "calculationmode", "mode"],
        ["MinOrderTotal"] = ["minordervalue", "minordertotal", "minprice", "minsubtotal"],
        ["MaxOrderTotal"] = ["maxordervalue", "maxordertotal", "maxprice", "maxsubtotal"],
        ["IncludeTaxInThreshold"] = ["includetaxinthreshold", "taxincludedthreshold"],
        ["MinWeightKg"] = ["minweightkg", "minweight"],
        ["MaxWeightKg"] = ["maxweightkg", "maxweight"],
        ["MinQuantity"] = ["minquantity", "minqty", "minitems"],
        ["MaxQuantity"] = ["maxquantity", "maxqty", "maxitems"],
        ["DaysFrom"] = ["mindeliverydays", "daysfrom", "mindays"],
        ["DaysTo"] = ["maxdeliverydays", "daysto", "maxdays"],
        ["IsNextDay"] = ["nextday", "isnextday", "nextdaydelivery"],
        ["IsEnabled"] = ["enabled", "isenabled", "active"],
        ["ProviderKey"] = ["provider", "providerkey", "shippingprovider"],
        ["ServiceType"] = ["servicecode", "servicetype", "carrierservice"],
        ["Description"] = ["description", "notes", "deliverynote"],

        // Reviews
        ["ProductHandle"] = ["producthandle", "handle", "productslug", "slug"],
        ["ProductSku"] = ["productsku", "sku", "variantsku", "productsearchcode"],
        ["ExternalProductId"] = ["productid", "externalproductid"],
        ["Rating"] = ["rating", "stars", "score", "reviewscore"],
        ["Body"] = ["body", "review", "reviewcontent", "comments", "content", "text"],
        ["AuthorName"] = ["reviewername", "author", "authorname", "displayname", "customername", "name"],
        ["AuthorEmail"] = ["revieweremail", "authoremail", "email"],
        ["ReviewerLocation"] = ["location", "reviewerlocation"],
        ["VariantSummary"] = ["variant", "variantsummary", "productvariant"],
        ["DateReviewedUtc"] = ["reviewdate", "datereviewed", "datecreated", "createdat", "date"],
        ["Source"] = ["source", "sourceprovider"],
        ["Curated"] = ["curated"],
        ["IsVerifiedBuyer"] = ["verified", "verifiedbuyer", "isverifiedbuyer"],
        ["MerchantReply"] = ["reply", "merchantreply", "replycontent", "response"],
        ["MerchantReplyDateUtc"] = ["replydate", "merchantreplydate", "repliedat"],
        ["PictureUrls"] = ["pictureurls", "photourls", "photos", "images", "imageurls"],
        ["ExternalReviewId"] = ["metaobjecthandle", "externalreviewid", "reviewid"]
    };

    public string Alias => AdapterAlias;
    public string DisplayName => "Generic / Custom CSV";
    public string Description => "Flexible CSV/TSV mapper for WooCommerce, BigCommerce, Magento, ERP exports, or custom spreadsheets with fuzzy column matching.";
    public IReadOnlyList<DataSyncEntityType> SupportedEntities =>
    [
        DataSyncEntityType.Products,
        DataSyncEntityType.Inventory,
        DataSyncEntityType.Customers,
        DataSyncEntityType.Orders,
        DataSyncEntityType.Shipping,
        DataSyncEntityType.Reviews
    ];
    public bool SupportsApiPull => false;
    public bool SupportsExport => false;

    public bool CanDetect(
        IReadOnlyList<string> headers,
        out DataSyncEntityType? detectedEntityType,
        out double confidence)
    {
        detectedEntityType = null;
        confidence = 0.25;

        if (headers.Count == 0)
        {
            return false;
        }

        var normalized = headers.Select(NormalizeToken).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (normalized.Any(h => h is "rating" or "stars" or "reviewscore") &&
            normalized.Any(h => h is "body" or "review" or "comments" or "reviewcontent" or "reviewername" or "producthandle"))
        {
            detectedEntityType = DataSyncEntityType.Reviews;
            confidence = 0.72;
            return true;
        }

        if (normalized.Any(h => h is "ordernumber" or "orderid" or "invoicenumber" or "ordertotal" or "lineitemsku"))
        {
            detectedEntityType = DataSyncEntityType.Orders;
            confidence = 0.65;
            return true;
        }

        if (normalized.Any(h => h is "shippingoption" or "optionname" or "shippingzone" or "ratetype") &&
            normalized.Any(h => h is "countrycode" or "country" or "destinationcountry" or "zone" or "zonename"))
        {
            detectedEntityType = DataSyncEntityType.Shipping;
            confidence = 0.70;
            return true;
        }

        if (normalized.Any(h => h is "email" or "emailaddress" or "customeremail") &&
            normalized.Any(h => h is "firstname" or "lastname" or "customerid"))
        {
            detectedEntityType = DataSyncEntityType.Customers;
            confidence = 0.65;
            return true;
        }

        if (normalized.Any(h => h is "onhand" or "available" or "warehouse" or "location") &&
            normalized.Any(h => h is "sku" or "variantsku"))
        {
            detectedEntityType = DataSyncEntityType.Inventory;
            confidence = 0.6;
            return true;
        }

        if (normalized.Any(h => h is "sku" or "price" or "title" or "productname" or "handle" or "slug"))
        {
            detectedEntityType = DataSyncEntityType.Products;
            confidence = 0.55;
            return true;
        }

        return true;
    }

    public List<DataSyncColumnMappingDto> SuggestMappings(
        DataSyncEntityType entityType,
        IReadOnlyList<string> headers,
        IReadOnlyList<DataSyncTableRow> sampleRows)
    {
        var schemaFields = DataSyncTargetSchema.GetFields(entityType);
        var usedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappings = new List<DataSyncColumnMappingDto>(headers.Count);

        foreach (var header in headers)
        {
            var normalizedHeader = NormalizeToken(header);
            string? bestTarget = null;
            var bestConfidence = "unmapped";

            // Pass 1: exact normalized match to schema key or label
            foreach (var field in schemaFields)
            {
                if (usedTargets.Contains(field.Key))
                {
                    continue;
                }

                if (normalizedHeader.Equals(NormalizeToken(field.Key), StringComparison.OrdinalIgnoreCase) ||
                    normalizedHeader.Equals(NormalizeToken(field.Label), StringComparison.OrdinalIgnoreCase))
                {
                    bestTarget = field.Key;
                    bestConfidence = "exact";
                    break;
                }
            }

            // Pass 2: synonym match
            if (bestTarget == null)
            {
                foreach (var field in schemaFields)
                {
                    if (usedTargets.Contains(field.Key))
                    {
                        continue;
                    }

                    if (FieldSynonyms.TryGetValue(field.Key, out var synonyms) &&
                        synonyms.Any(s => normalizedHeader.Equals(s, StringComparison.OrdinalIgnoreCase)))
                    {
                        bestTarget = field.Key;
                        bestConfidence = "suggested";
                        break;
                    }
                }
            }

            if (bestTarget != null)
            {
                usedTargets.Add(bestTarget);
            }

            mappings.Add(new DataSyncColumnMappingDto
            {
                SourceHeader = header,
                TargetField = bestTarget,
                Confidence = bestConfidence,
                SampleValues = ShopifyCsvSourceAdapter.ExtractSamples(header, sampleRows)
            });
        }

        return mappings;
    }

    public Task<DataSyncTableDocument?> PullFromApiAsync(
        ShopifyGraphQlPullRequestDto request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<DataSyncTableDocument?>(null);

    private static string NormalizeToken(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var chars = input.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return new string(chars);
    }
}
