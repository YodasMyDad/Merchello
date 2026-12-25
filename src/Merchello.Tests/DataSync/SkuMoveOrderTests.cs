using Merchello.Core.DataSync.Services.Processors;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

public class SkuMoveOrderTests
{
    [Fact]
    public void Sort_LongChainInTheWrongOrder_PutsTheOwnerOfASkuFirst()
    {
        var moves = Enumerable.Range(1, 20_000).Select(i => (Current: $"s-{i}", New: $" S-{i + 1} ")).ToList();

        var sorted = SkuMoveOrder.Sort(moves, m => m.Current, m => m.New);

        sorted.ShouldBe(moves.AsEnumerable().Reverse());
    }

    [Fact]
    public void Sort_Ring_ReturnsEveryMoveOnce()
    {
        List<(string Current, string New)> moves = [("A", "B"), ("B", "C"), ("C", "A"), ("D", "D"), ("E", "")];

        SkuMoveOrder.Sort(moves, m => m.Current, m => m.New).ShouldBe(moves, ignoreOrder: true);
    }
}
