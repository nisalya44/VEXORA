using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class UndoHistoryTests
{
    [Fact]
    public void RestoresRemovedItemsToTheirPlaces()
    {
        var list = new List<string> { "a", "b", "c", "d", "e" };
        var removed = UndoHistory.Positions(list, new[] { "d", "b" });
        list.Remove("b"); list.Remove("d");
        UndoHistory.Restore(list, removed);
        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, list);
    }

    [Fact]
    public void KeepsLaterAdditionsAndSkipsDuplicates()
    {
        var list = new List<string> { "a", "b", "c" };
        var removed = UndoHistory.Positions(list, list.ToList());
        list.Clear(); list.Add("c"); list.Add("z");
        UndoHistory.Restore(list, removed, (x, y) => x == y);
        Assert.Equal(new[] { "a", "b", "c", "z" }, list);
    }

    [Fact]
    public void UndoesNewestFirstAndKeepsOnlyTheLimit()
    {
        var history = new UndoHistory();
        var ran = new List<int>();
        for (int i = 0; i < UndoHistory.Limit + 5; i++) { int n = i; history.Push("s" + n, () => ran.Add(n)); }
        Assert.Equal("s24", history.Undo());
        while (history.Undo() != null) { }
        Assert.Equal(UndoHistory.Limit, ran.Count);
        Assert.Equal(5, ran[^1]);
    }
}
