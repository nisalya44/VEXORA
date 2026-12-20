using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
namespace Vexora.App;

/// <summary>
/// A grid of equally sized cards that only creates the cards that are on screen (plus one row above and below).
/// With thousands of screenshots only a few dozen visuals exist at any time, so scrolling and filtering stay smooth.
/// Cards share the row width evenly: ItemWidth is the minimum card width, ItemHeight is the fixed card height.
/// </summary>
public class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty =
        DependencyProperty.Register(nameof(ItemWidth), typeof(double), typeof(VirtualizingWrapPanel), new FrameworkPropertyMetadata(220d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty ItemHeightProperty =
        DependencyProperty.Register(nameof(ItemHeight), typeof(double), typeof(VirtualizingWrapPanel), new FrameworkPropertyMetadata(210d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ItemWidth { get => (double)GetValue(ItemWidthProperty); set => SetValue(ItemWidthProperty, value); }
    public double ItemHeight { get => (double)GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }

    private Size _extent, _viewport;
    private Point _offset;
    private int _perRow = 1;
    private double _cellWidth = 220;
    private int _firstIndex = -1, _lastIndex = -1;

    private int ItemCount => ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;

    // ------------------------------------------------------------------ layout
    protected override Size MeasureOverride(Size availableSize)
    {
        _ = InternalChildren;                                              // touching it first is what creates the item container generator
        double width = double.IsInfinity(availableSize.Width) ? ItemWidth : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? ItemHeight * 4 : availableSize.Height;
        double itemH = Math.Max(1, ItemHeight), itemW = Math.Max(1, ItemWidth);
        int count = ItemCount;

        _perRow = Math.Max(1, (int)Math.Floor(width / itemW));
        _cellWidth = width / _perRow;
        int rows = (int)Math.Ceiling(count / (double)_perRow);
        UpdateScrollInfo(new Size(width, rows * itemH), new Size(width, height));

        if (count == 0) { _firstIndex = _lastIndex = -1; CleanUp(0, -1); return new Size(width, double.IsInfinity(availableSize.Height) ? 0 : height); }

        int firstRow = Math.Max(0, (int)Math.Floor(_offset.Y / itemH) - 1);                        // one spare row above
        int lastRow = Math.Min(rows - 1, (int)Math.Ceiling((_offset.Y + height) / itemH));         // and one below
        _firstIndex = firstRow * _perRow;
        _lastIndex = Math.Min(count - 1, (lastRow + 1) * _perRow - 1);

        Realize(_firstIndex, _lastIndex, new Size(_cellWidth, itemH));
        CleanUp(_firstIndex, _lastIndex);
        return new Size(width, double.IsInfinity(availableSize.Height) ? Math.Min(_extent.Height, height) : height);
    }

    private void Realize(int first, int last, Size cell)
    {
        var gen = ItemContainerGenerator;
        var start = gen.GeneratorPositionFromIndex(first);
        int childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
        using (gen.StartAt(start, GeneratorDirection.Forward, true))
        {
            for (int i = first; i <= last; i++, childIndex++)
            {
                var child = (UIElement)gen.GenerateNext(out bool isNew);
                if (isNew)
                {
                    if (childIndex >= InternalChildren.Count) AddInternalChild(child); else InsertInternalChild(childIndex, child);
                    gen.PrepareItemContainer(child);
                }
                child.Measure(cell);
            }
        }
    }

    /// <summary>Releases the cards that scrolled out of range so they (and their thumbnails' references) can be collected.</summary>
    private void CleanUp(int first, int last)
    {
        var gen = ItemContainerGenerator;
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            int index = gen.IndexFromGeneratorPosition(pos);
            if (index < first || index > last) { gen.Remove(pos, 1); RemoveInternalChildRange(i, 1); }
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var gen = ItemContainerGenerator;
        double itemH = Math.Max(1, ItemHeight);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = gen.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index < 0) continue;
            int row = index / _perRow, col = index % _perRow;
            InternalChildren[i].Arrange(new Rect(col * _cellWidth, row * itemH - _offset.Y, _cellWidth, itemH));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.OldPosition.Index, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Reset:
                if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
                break;
        }
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || index >= ItemCount) return;
        EnsureRowVisible(index / _perRow);
    }

    private void EnsureRowVisible(int row)
    {
        double itemH = Math.Max(1, ItemHeight);
        double top = row * itemH, bottom = top + itemH;
        if (top < _offset.Y) SetVerticalOffset(top);
        else if (bottom > _offset.Y + _viewport.Height) SetVerticalOffset(bottom - _viewport.Height);
    }

    // ------------------------------------------------------------------ scrolling (IScrollInfo)
    private void UpdateScrollInfo(Size extent, Size viewport)
    {
        bool changed = extent != _extent || viewport != _viewport;
        _extent = extent; _viewport = viewport;
        double maxY = Math.Max(0, extent.Height - viewport.Height);
        if (_offset.Y > maxY) _offset.Y = maxY;
        if (_offset.Y < 0) _offset.Y = 0;
        if (changed) ScrollOwner?.InvalidateScrollInfo();
    }

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset.Y;

    public void SetHorizontalOffset(double offset) { }
    public void SetVerticalOffset(double offset)
    {
        double maxY = Math.Max(0, _extent.Height - _viewport.Height);
        offset = Math.Clamp(double.IsNaN(offset) ? 0 : offset, 0, maxY);
        if (Math.Abs(offset - _offset.Y) < 0.5) return;
        _offset.Y = offset;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    private double Step => Math.Max(24, ItemHeight / 4);
    public void LineUp() => SetVerticalOffset(_offset.Y - Step);
    public void LineDown() => SetVerticalOffset(_offset.Y + Step);
    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height);
    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - Step * 2);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + Step * 2);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        DependencyObject? d = visual;
        while (d != null && !ReferenceEquals(VisualTreeHelper.GetParent(d), this)) d = VisualTreeHelper.GetParent(d);
        if (d is UIElement child)
        {
            int slot = InternalChildren.IndexOf(child);
            if (slot >= 0)
            {
                int index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(slot, 0));
                if (index >= 0) EnsureRowVisible(index / _perRow);
            }
        }
        return rectangle;
    }
}
