using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FotoStudio;

/// <summary>Kachelansicht, die nur sichtbare Kacheln erzeugt – nötig für 100.000 Fotos.</summary>
public class TilePanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty TileSizeProperty = DependencyProperty.Register(nameof(TileSize), typeof(double), typeof(TilePanel),
        new FrameworkPropertyMetadata(130.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    /// <summary>Kantenlänge des Bildes; Rand und Beschriftung kommen dazu.</summary>
    public double TileSize { get => (double)GetValue(TileSizeProperty); set => SetValue(TileSizeProperty, value); }

    double TileW => TileSize + 14;
    double TileH => TileSize + 50;
    int _cols = 1;
    double _offset;
    Size _extent, _viewport;

    int Count => ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;

    protected override Size MeasureOverride(Size available)
    {
        var children = InternalChildren; // initialisiert den Generator
        var gen = ItemContainerGenerator;
        double w = double.IsInfinity(available.Width) ? 800 : available.Width, h = double.IsInfinity(available.Height) ? 600 : available.Height;
        int count = Count, cols = Math.Max(1, (int)(w / TileW));
        if (cols != _cols && _offset > 0) _offset = Math.Floor(_offset / TileH) * _cols / cols * TileH; // Ausschnitt beibehalten
        _cols = cols;
        int rows = (count + _cols - 1) / _cols;
        _extent = new Size(w, rows * TileH);
        _viewport = new Size(w, h);
        _offset = Math.Clamp(_offset, 0, Math.Max(0, _extent.Height - h));
        ScrollOwner?.InvalidateScrollInfo();

        // Eine Reihe Reserve oben und unten, damit die Pfeiltasten weiterkommen.
        int first = Math.Max(0, (int)(_offset / TileH) - 1) * _cols;
        int last = Math.Min(count - 1, ((int)((_offset + h) / TileH) + 2) * _cols - 1);

        for (int i = children.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            int index = gen.IndexFromGeneratorPosition(pos);
            if (index >= first && index <= last) continue;
            gen.Remove(pos, 1);
            RemoveInternalChildRange(i, 1);
        }
        if (first <= last)
        {
            var start = gen.GeneratorPositionFromIndex(first);
            int at = start.Offset == 0 ? start.Index : start.Index + 1;
            using (gen.StartAt(start, GeneratorDirection.Forward, true))
                for (int i = first; i <= last; i++, at++)
                {
                    var child = (UIElement)gen.GenerateNext(out bool isNew);
                    if (isNew)
                    {
                        if (at >= children.Count) AddInternalChild(child); else InsertInternalChild(at, child);
                        gen.PrepareItemContainer(child);
                    }
                    child.Measure(new Size(TileW, TileH));
                }
        }
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size size)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            InternalChildren[i].Arrange(new Rect(index % _cols * TileW, index / _cols * TileH - _offset, TileW, TileH));
        }
        return size;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs e)
    {
        if (e.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Remove or System.Collections.Specialized.NotifyCollectionChangedAction.Replace)
            RemoveInternalChildRange(e.Position.Index, e.ItemUICount);
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        double top = index / _cols * TileH;
        if (top < _offset) SetVerticalOffset(top);
        else if (top + TileH > _offset + _viewport.Height) SetVerticalOffset(top + TileH - _viewport.Height);
        UpdateLayout();
    }

    public Rect MakeVisible(Visual visual, Rect r)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
            if (InternalChildren[i] == visual || InternalChildren[i].IsAncestorOf(visual))
            {
                BringIndexIntoView(ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0)));
                break;
            }
        return r;
    }

    public void SetVerticalOffset(double o)
    {
        o = Math.Clamp(o, 0, Math.Max(0, _extent.Height - _viewport.Height));
        if (o == _offset) return;
        _offset = o;
        InvalidateMeasure();
    }

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset;
    public ScrollViewer? ScrollOwner { get; set; }
    public void LineUp() => SetVerticalOffset(_offset - 40);
    public void LineDown() => SetVerticalOffset(_offset + 40);
    public void PageUp() => SetVerticalOffset(_offset - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offset + _viewport.Height);
    public void MouseWheelUp() => SetVerticalOffset(_offset - TileH * 0.7);
    public void MouseWheelDown() => SetVerticalOffset(_offset + TileH * 0.7);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double o) { }
}
