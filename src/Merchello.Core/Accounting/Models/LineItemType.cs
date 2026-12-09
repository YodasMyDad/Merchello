namespace Merchello.Core.Accounting.Models;

public enum LineItemType
{
    Product,
    Custom,
    Shipping,
    Discount,
    Addon,
    GiftCard = 5,
    PaymentFee = 50
}
