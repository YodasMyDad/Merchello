namespace Merchello.Site.Shared.Services;

/// <summary>
/// Maps the starter site's editorial banners, category photography, sample catalog products,
/// and color variants to bundled static assets under <c>wwwroot/images/starter/</c>
/// (packaged inside the StarterSite NuGet template).
/// </summary>
public static class StarterProductImageCatalog
{
    public const string HeroImagePath = "/images/starter/hero-storefront.jpg";
    public const string PromoImagePath = "/images/starter/promo-essentials.jpg";

    private static readonly (string Keyword, string RelativePath)[] ProductMappings =
    [
        ("v-neck", "/images/starter/products/tshirt-vneck.jpg"),
        ("graphic", "/images/starter/products/tshirt-graphic.jpg"),
        ("limited edition tee", "/images/starter/products/tshirt-graphic.jpg"),
        ("vintage tee", "/images/starter/products/tshirt-graphic.jpg"),
        ("zip hoodie", "/images/starter/products/hoodie-zip.jpg"),
        ("heritage collection hoodie", "/images/starter/products/hoodie-burgundy.jpg"),
        ("lightweight summer hoodie", "/images/starter/products/hoodie-white.jpg"),
        ("hoodie", "/images/starter/products/hoodie-pullover.jpg"),
        ("polo", "/images/starter/products/polo-shirt.jpg"),
        ("denim jacket", "/images/starter/products/jacket-denim.jpg"),
        ("softshell jacket", "/images/starter/products/jacket-bomber-black.jpg"),
        ("jacket", "/images/starter/products/jacket-bomber.jpg"),
        ("beanie", "/images/starter/products/beanie-knit.jpg"),
        ("cap", "/images/starter/products/cap-baseball.jpg"),
        ("backpack", "/images/starter/products/bag-backpack.jpg"),
        ("tote", "/images/starter/products/bag-tote.jpg"),
        ("travel mug", "/images/starter/products/mug-travel.jpg"),
        ("mug", "/images/starter/products/mug-ceramic.jpg"),
        ("poster", "/images/starter/products/poster-art.jpg"),
        ("sticker", "/images/starter/products/accessories-stickers.jpg"),
        ("pin", "/images/starter/products/accessories-stickers.jpg"),
        ("gift card", "/images/starter/products/digital-giftcard.jpg"),
        ("lookbook", "/images/starter/products/digital-giftcard.jpg"),
        ("digital", "/images/starter/products/digital-giftcard.jpg"),
        ("custom print", "/images/starter/products/poster-art.jpg"),
        ("organic crew neck", "/images/starter/products/tshirt-forest.jpg"),
        ("tee", "/images/starter/products/tshirt-classic.jpg"),
        ("t-shirt", "/images/starter/products/tshirt-classic.jpg"),
        ("crew neck", "/images/starter/products/tshirt-classic.jpg")
    ];

    private static readonly (string Keyword, string RelativePath)[] ProductTypeMappings =
    [
        ("t-shirt", "/images/starter/products/tshirt-classic.jpg"),
        ("hoodie", "/images/starter/products/hoodie-pullover.jpg"),
        ("polo", "/images/starter/products/polo-shirt.jpg"),
        ("jacket", "/images/starter/products/jacket-bomber.jpg"),
        ("cap", "/images/starter/products/cap-baseball.jpg"),
        ("hat", "/images/starter/products/cap-baseball.jpg"),
        ("bag", "/images/starter/products/bag-tote.jpg"),
        ("mug", "/images/starter/products/mug-ceramic.jpg"),
        ("accessories", "/images/starter/products/accessories-stickers.jpg"),
        ("digital", "/images/starter/products/digital-giftcard.jpg")
    ];

    public static string? GetColorHex(string? colorName) =>
        colorName?.Trim().ToLowerInvariant() switch
        {
            "black" => "#18181b",
            "white" => "#f8fafc",
            "navy" => "#1e3a5f",
            "grey" or "gray" => "#71717a",
            "heather grey" or "heather gray" => "#9ca3af",
            "charcoal" => "#374151",
            "burgundy" => "#7f1d1d",
            "forest green" => "#166534",
            "olive" => "#556b2f",
            "red" => "#dc2626",
            "royal blue" => "#2563eb",
            "sky blue" => "#7dd3fc",
            "pink" => "#ec4899",
            "natural" => "#e7dfd1",
            _ => null
        };

    public static string GetCategoryImagePath(string? urlSegment, string? categoryName)
    {
        var key = $"{urlSegment} {categoryName}".ToLowerInvariant();

        if (key.Contains("clothing") || key.Contains("apparel") || key.Contains("shirt") || key.Contains("hoodie"))
            return "/images/starter/cat-clothing.jpg";
        if (key.Contains("headwear") || key.Contains("cap") || key.Contains("hat"))
            return "/images/starter/cat-headwear.jpg";
        if (key.Contains("bag") || key.Contains("tote"))
            return "/images/starter/cat-bags.jpg";
        if (key.Contains("drinkware") || key.Contains("mug"))
            return "/images/starter/cat-drinkware.jpg";
        if (key.Contains("digital"))
            return "/images/starter/cat-digital.jpg";
        if (key.Contains("accessor"))
            return "/images/starter/cat-accessories.jpg";

        return "/images/starter/cat-clothing.jpg";
    }

    public static string? GetProductImagePath(string? productName, string? productTypeName = null)
    {
        if (!string.IsNullOrWhiteSpace(productName))
        {
            foreach (var (keyword, path) in ProductMappings)
            {
                if (productName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(productTypeName))
        {
            foreach (var (keyword, path) in ProductTypeMappings)
            {
                if (productTypeName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
            }
        }

        return null;
    }

    public static string? GetVariantImagePath(
        string? productName,
        string? colorName,
        string? productTypeName = null)
    {
        if (string.IsNullOrWhiteSpace(colorName))
        {
            return GetProductImagePath(productName, productTypeName);
        }

        var name = (productName ?? "").ToLowerInvariant();
        var type = (productTypeName ?? "").ToLowerInvariant();
        var color = colorName.Trim().ToLowerInvariant();

        // T-Shirts & Crew Necks
        if (name.Contains("tee") || name.Contains("t-shirt") || name.Contains("crew neck") || name.Contains("v-neck") || type.Contains("t-shirt"))
        {
            if (name.Contains("graphic") && color == "white")
                return "/images/starter/products/tshirt-graphic.jpg";

            return color switch
            {
                "black" or "charcoal" => "/images/starter/products/tshirt-classic.jpg",
                "white" or "natural" => "/images/starter/products/tshirt-white.jpg",
                "navy" or "royal blue" => "/images/starter/products/tshirt-navy.jpg",
                "forest green" or "olive" => "/images/starter/products/tshirt-forest.jpg",
                "burgundy" => "/images/starter/products/tshirt-burgundy.jpg",
                "red" => "/images/starter/products/tshirt-red.jpg",
                "grey" or "gray" or "heather grey" => "/images/starter/products/tshirt-vneck.jpg",
                _ => GetProductImagePath(productName, productTypeName)
            };
        }

        // Hoodies
        if (name.Contains("hoodie") || type.Contains("hoodie"))
        {
            if (name.Contains("zip") && color == "navy")
                return "/images/starter/products/hoodie-zip.jpg";

            return color switch
            {
                "black" or "charcoal" => "/images/starter/products/hoodie-pullover.jpg",
                "navy" => "/images/starter/products/hoodie-navy.jpg",
                "grey" or "gray" or "heather grey" => "/images/starter/products/hoodie-grey.jpg",
                "burgundy" => "/images/starter/products/hoodie-burgundy.jpg",
                "forest green" => "/images/starter/products/hoodie-forest.jpg",
                "white" or "sky blue" => "/images/starter/products/hoodie-white.jpg",
                _ => GetProductImagePath(productName, productTypeName)
            };
        }

        // Caps
        if (name.Contains("cap"))
        {
            return color switch
            {
                "black" or "grey" or "heather grey" => "/images/starter/products/cap-baseball.jpg",
                "navy" => "/images/starter/products/cap-navy.jpg",
                "white" => "/images/starter/products/cap-white.jpg",
                "olive" => "/images/starter/products/cap-olive.jpg",
                "red" or "burgundy" => "/images/starter/products/cap-red.jpg",
                _ => "/images/starter/products/cap-baseball.jpg"
            };
        }

        // Beanies
        if (name.Contains("beanie"))
        {
            return color switch
            {
                "forest green" => "/images/starter/products/beanie-knit.jpg",
                "black" or "grey" => "/images/starter/products/beanie-black.jpg",
                "navy" => "/images/starter/products/beanie-navy.jpg",
                "burgundy" => "/images/starter/products/beanie-burgundy.jpg",
                _ => "/images/starter/products/beanie-knit.jpg"
            };
        }

        // Jackets
        if (name.Contains("jacket") || type.Contains("jacket"))
        {
            if (name.Contains("denim") && (color is "navy" or "sky blue"))
                return "/images/starter/products/jacket-denim.jpg";

            return color switch
            {
                "olive" => "/images/starter/products/jacket-bomber.jpg",
                "black" or "charcoal" => "/images/starter/products/jacket-bomber-black.jpg",
                "navy" or "sky blue" => "/images/starter/products/jacket-denim.jpg",
                _ => GetProductImagePath(productName, productTypeName)
            };
        }

        // Tote Bags
        if (name.Contains("tote"))
        {
            return color switch
            {
                "black" => "/images/starter/products/bag-tote-black.jpg",
                "navy" => "/images/starter/products/bag-tote-navy.jpg",
                _ => "/images/starter/products/bag-tote.jpg"
            };
        }

        // Ceramic & Travel Mugs
        if (name.Contains("mug") || type.Contains("mug"))
        {
            if (name.Contains("travel") && color == "black")
                return "/images/starter/products/mug-travel.jpg";

            return color switch
            {
                "black" => "/images/starter/products/mug-ceramic-black.jpg",
                "navy" => "/images/starter/products/mug-ceramic-navy.jpg",
                _ => "/images/starter/products/mug-ceramic.jpg"
            };
        }

        return GetProductImagePath(productName, productTypeName);
    }
}
