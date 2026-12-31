using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A guest who opens a customer's recovery link gets a copy. When the customer pays for the original, exactly the copied
/// units leave the guest's basket.
/// </summary>
public class RecoveredItemsTests
{
    private readonly Guid _sourceBasketId = Guid.NewGuid();

    [Theory]
    [InlineData(3, 3, 0)] // as copied
    [InlineData(3, 1, 0)] // the shopper took some out
    [InlineData(3, 5, 2)] // the shopper added two
    public void PaidCopies_LeaveTheBasket(int copied, int inBasket, int expected)
    {
        var copy = CreateBasket(copied);
        RecoveredItems.MarkAsCopyOf(copy, _sourceBasketId);
        copy.LineItems[0].Quantity = inBasket;

        RecoveredItems.RemoveCopiesOf(copy, new HashSet<Guid> { _sourceBasketId });

        copy.LineItems.Sum(li => li.Quantity).ShouldBe(expected);
        RecoveredItems.GetSourceBasketIds(copy).ShouldBeEmpty(); // not a second time
        RecoveredItems.IsFromLink(copy).ShouldBeTrue();
    }

    [Fact]
    public void OtherPaidBasket_TakesNothingOut()
    {
        var copy = CreateBasket(3);
        RecoveredItems.MarkAsCopyOf(copy, _sourceBasketId);

        RecoveredItems.RemoveCopiesOf(copy, new HashSet<Guid> { Guid.NewGuid() });

        copy.LineItems.Sum(li => li.Quantity).ShouldBe(3);
        RecoveredItems.GetSourceBasketIds(copy).ShouldBe([_sourceBasketId]);
    }

    /// <summary>The merge kept the larger quantity, so only the units that came on top are copies.</summary>
    [Theory]
    [InlineData(1, 3, 1)]
    [InlineData(3, 1, 3)]
    public void MergedLine_KeepsTheUnitsOfTheShopper(int own, int copied, int expected)
    {
        var copy = CreateBasket(copied);
        RecoveredItems.MarkAsCopyOf(copy, _sourceBasketId);
        var basket = CreateBasket(own);
        var before = RecoveredItems.TakeSnapshot(basket);
        basket.LineItems[0].Quantity = Math.Max(own, copied);

        RecoveredItems.CarryOver(basket, copy, before, new Dictionary<Guid, LineItem> { [copy.LineItems[0].Id] = basket.LineItems[0] });
        RecoveredItems.RemoveCopiesOf(basket, new HashSet<Guid> { _sourceBasketId });

        basket.LineItems.Sum(li => li.Quantity).ShouldBe(expected);
    }

    [Fact]
    public void CopyThatTheShopperAddedTo_HoldsMoreThanCopies()
    {
        var copy = CreateBasket(3);
        RecoveredItems.MarkAsCopyOf(copy, _sourceBasketId);
        RecoveredItems.HoldsOnlyCopiesOf(copy, _sourceBasketId).ShouldBeTrue();
        RecoveredItems.HoldsOnlyCopiesOf(copy, Guid.NewGuid()).ShouldBeFalse();

        copy.LineItems[0].Quantity = 4;

        RecoveredItems.HoldsOnlyCopiesOf(copy, _sourceBasketId).ShouldBeFalse();
    }

    private static Basket CreateBasket(int quantity) => new()
    {
        LineItems = [LineItemFactory.CreateCustomLineItem(Guid.Empty, "Gift wrap", "WRAP", 4m, cost: 0m, quantity, isTaxable: false, taxRate: 0m)]
    };
}
