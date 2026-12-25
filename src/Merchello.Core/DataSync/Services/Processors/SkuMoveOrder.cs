namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Puts variants that give up a SKU before the ones that get it, so that a chain of any length is saved in one pass.
/// Variants that want each other's SKU (a ring) come in any order. Every one of them fails, so they keep their SKUs.
/// </summary>
internal static class SkuMoveOrder
{
    public static List<T> Sort<T>(IReadOnlyList<T> moves, Func<T, string?> currentSku, Func<T, string?> newSku)
    {
        var owners = Enumerable.Range(0, moves.Count)
            .ToLookup(i => currentSku(moves[i])?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        List<T> sorted = [];
        HashSet<int> seen = [];
        Stack<(int Index, bool AreOwnersDone)> stack = [];
        for (var i = 0; i < moves.Count; i++)
        {
            stack.Push((i, false));
            while (stack.TryPop(out var next))
            {
                if (next.AreOwnersDone)
                {
                    sorted.Add(moves[next.Index]);
                }
                else if (seen.Add(next.Index))
                {
                    stack.Push((next.Index, true));
                    var wanted = newSku(moves[next.Index])?.Trim();
                    foreach (var owner in string.IsNullOrEmpty(wanted) ? [] : owners[wanted])
                    {
                        stack.Push((owner, false));
                    }
                }
            }
        }

        return sorted;
    }
}
