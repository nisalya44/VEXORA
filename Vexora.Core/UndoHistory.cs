namespace Vexora.Core;

/// <summary>The removals that Ctrl+Z can bring back, newest first. Lives only until VEXORA closes.</summary>
public sealed class UndoHistory
{
    public const int Limit = 20;
    private readonly List<(string Label, Action Undo)> _steps = new();

    public void Push(string label, Action undo)
    {
        _steps.Add((label, undo));
        if (_steps.Count > Limit) _steps.RemoveAt(0);
    }

    /// <summary>Runs the newest step and returns its label, or null when there is nothing to undo.</summary>
    public string? Undo()
    {
        if (_steps.Count == 0) return null;
        var step = _steps[^1];
        _steps.RemoveAt(_steps.Count - 1);
        step.Undo();
        return step.Label;
    }

    /// <summary>The items about to be removed, each with its current position.</summary>
    public static List<(int Index, T Item)> Positions<T>(IList<T> list, IEnumerable<T> removing)
    {
        var wanted = removing.ToHashSet();
        return list.Select((item, index) => (Index: index, Item: item)).Where(x => wanted.Contains(x.Item)).ToList();
    }

    /// <summary>Puts removed items back where they were. Anything added since stays; an item that is already there is skipped.</summary>
    public static void Restore<T>(IList<T> list, IEnumerable<(int Index, T Item)> removed, Func<T, T, bool>? same = null)
    {
        foreach (var (index, item) in removed.OrderBy(x => x.Index))
        {
            if (same != null && list.Any(x => same(x, item))) continue;
            list.Insert(Math.Min(index, list.Count), item);
        }
    }
}
