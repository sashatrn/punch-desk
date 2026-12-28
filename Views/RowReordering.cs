using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PunchDesk.Views;

internal sealed class RowReordering
{
    private const double DragThreshold = 4;
    private const double ScrollEdge = 24;
    private readonly ItemsControl _items;
    private readonly ScrollViewer _scroll;
    private readonly Control _dropArea;
    private readonly Border _insertionLine;
    private readonly Action<int, int> _move;
    private readonly DispatcherTimer _scrollTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private Drag? _drag;

    internal RowReordering(Window owner, ItemsControl items, ScrollViewer scroll, Control dropArea, Border insertionLine,
        Action<int, int> move)
    {
        _items = items;
        _scroll = scroll;
        _dropArea = dropArea;
        _insertionLine = insertionLine;
        _move = move;
        dropArea.PointerPressed += BeginDrag;
        dropArea.PointerMoved += MoveDrag;
        dropArea.PointerReleased += ReleaseDrag;
        dropArea.PointerCaptureLost += (_, e) => { if (_drag?.Pointer == e.Pointer) EndDrag(); };
        dropArea.DetachedFromVisualTree += (_, _) => EndDrag();
        scroll.ScrollChanged += (_, _) => { if (_drag is { IsActive: true } drag) UpdateInsertionLine(drag); };
        owner.AddHandler(InputElement.KeyDownEvent, ReorderByKey, RoutingStrategies.Tunnel);
        owner.Deactivated += (_, _) => EndDrag();
        owner.Closed += (_, _) => EndDrag();
        _scrollTimer.Tick += (_, _) => ScrollWhileDragging();
    }

    private void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (_drag is not null || _items.Items.Count < 2 || e.Source is not Visual source ||
            source.GetSelfAndVisualAncestors().OfType<Border>().FirstOrDefault(border => border.Classes.Contains("reorder-handle")) is not { } handle ||
            handle.DataContext is not { } item || handle.FindAncestorOfType<Border>() is not { } row ||
            !_items.Items.Contains(item) || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
            return;

        handle.Focus();
        _drag = new Drag(item, row, e.Pointer, e.GetPosition(_dropArea), handle.Name);
        _dropArea.Cursor = handle.Cursor;
        e.Pointer.Capture(_dropArea);
        e.Handled = true;
    }

    private void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (_drag is not { } drag || drag.Pointer != e.Pointer)
            return;

        drag.Position = e.GetPosition(_dropArea);
        if (!drag.IsActive)
        {
            var distance = drag.Position - drag.Origin;
            if (Math.Abs(distance.X) < DragThreshold && Math.Abs(distance.Y) < DragThreshold)
                return;

            drag.IsActive = true;
            drag.Row.Classes.Set("dragging", true);
            _scrollTimer.Start();
        }
        UpdateInsertionLine(drag);
        e.Handled = true;
    }

    private void ReleaseDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag is not { } drag || drag.Pointer != e.Pointer ||
            e.GetCurrentPoint(_dropArea).Properties.IsLeftButtonPressed)
            return;

        drag.Position = e.GetPosition(_dropArea);
        var position = FindInsertion(drag);
        EndDrag();
        if (position is { } insertion)
        {
            var source = _items.Items.IndexOf(drag.Item);
            var destination = insertion.Index > source ? insertion.Index - 1 : insertion.Index;
            MoveItem(drag.Item, source, destination, drag.FocusName);
        }
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (_drag is not { } drag)
            return;

        _drag = null;
        _scrollTimer.Stop();
        _insertionLine.IsVisible = false;
        drag.Row.Classes.Set("dragging", false);
        _dropArea.ClearValue(InputElement.CursorProperty);
        if (drag.Pointer.Captured == _dropArea)
            drag.Pointer.Capture(null);
    }

    private (int Index, double Y)? FindInsertion(Drag drag)
    {
        if (!drag.IsActive || !new Rect(_dropArea.Bounds.Size).Contains(drag.Position))
            return null;

        // This list is not virtualized, so row coordinates remain available while scrolling.
        var offset = _scroll.Offset.Y;
        var pointerY = drag.Position.Y + offset;
        var bottom = 0d;
        for (var index = 0; index < _items.Items.Count; index++)
        {
            if (_items.ContainerFromIndex(index) is not Control row || row.TranslatePoint(default, _items) is not { } top)
                return null;

            if (pointerY < top.Y + row.Bounds.Height / 2)
                return (index, top.Y - offset);
            bottom = top.Y + row.Bounds.Height;
        }
        return (_items.Items.Count, bottom - offset);
    }

    private void UpdateInsertionLine(Drag drag)
    {
        var insertion = FindInsertion(drag);
        _insertionLine.IsVisible = insertion.HasValue;
        if (insertion is { } target)
        {
            var maxY = Math.Max(0, _dropArea.Bounds.Height - _insertionLine.Height);
            _insertionLine.Margin = new Thickness(0, Math.Clamp(target.Y - 1, 0, maxY), 8, 0);
        }
    }

    private void ScrollWhileDragging()
    {
        if (_drag is not { } drag || !new Rect(_dropArea.Bounds.Size).Contains(drag.Position))
            return;

        var maxOffset = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        var distanceFromBottom = _dropArea.Bounds.Height - drag.Position.Y;
        var delta = Math.Max(0, ScrollEdge - distanceFromBottom) - Math.Max(0, ScrollEdge - drag.Position.Y);
        _scroll.Offset = new Vector(0, Math.Clamp(_scroll.Offset.Y + delta / 2, 0, maxOffset));
    }

    private void ReorderByKey(object? sender, KeyEventArgs e)
    {
        if (_drag is not null && e.Key == Key.Escape)
        {
            EndDrag();
            e.Handled = true;
            return;
        }

        if (_drag is not null || e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down) ||
            e.Source is not Control { DataContext: { } item } source || source.FindAncestorOfType<ItemsControl>() != _items)
            return;

        var index = _items.Items.IndexOf(item);
        MoveItem(item, index, index + (e.Key == Key.Up ? -1 : 1), source.Name);
        e.Handled = true;
    }

    private void MoveItem(object item, int source, int destination, string? focusName)
    {
        if (source < 0 || destination < 0 || destination >= _items.Items.Count || source == destination)
            return;

        _move(source, destination);
        Dispatcher.UIThread.Post(() =>
        {
            if (_items.ContainerFromItem(item) is not Control row)
                return;

            var focus = row.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == focusName && control.Focusable);
            focus?.Focus();
            row.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private sealed class Drag(object item, Border row, IPointer pointer, Point origin, string? focusName)
    {
        internal object Item { get; } = item;
        internal Border Row { get; } = row;
        internal IPointer Pointer { get; } = pointer;
        internal Point Origin { get; } = origin;
        internal Point Position { get; set; } = origin;
        internal string? FocusName { get; } = focusName;
        internal bool IsActive { get; set; }
    }
}
