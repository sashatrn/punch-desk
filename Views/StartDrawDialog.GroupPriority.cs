using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PunchDesk.Views;

public partial class StartDrawDialog
{
    private const double GroupDragThreshold = 4;
    private const double GroupScrollEdge = 24;
    private readonly DispatcherTimer _groupScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private GroupDrag? _groupDrag;

    private void InitializeGroupReordering()
    {
        AddHandler(KeyDownEvent, GroupPriorityKeyDown, RoutingStrategies.Tunnel);
        _groupScrollTimer.Tick += (_, _) => ScrollWhileDraggingGroup();
        Deactivated += (_, _) => EndGroupDrag();
        Closed += (_, _) => EndGroupDrag();
    }

    private void BeginGroupDrag(object? sender, PointerPressedEventArgs e)
    {
        if (_groupDrag is not null || _groupPriority.Count < 2 ||
            sender is not Border { DataContext: StartDrawGroup group } handle ||
            handle.FindAncestorOfType<Border>() is not { } row ||
            !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
            return;

        handle.Focus();
        _groupDrag = new GroupDrag(group, row, e.Pointer, e.GetPosition(GroupDropArea));
        GroupDropArea.Cursor = handle.Cursor;
        e.Pointer.Capture(GroupDropArea);
        e.Handled = true;
    }

    private void MoveGroupDrag(object? sender, PointerEventArgs e)
    {
        if (_groupDrag is not { } drag || drag.Pointer != e.Pointer)
            return;

        drag.Position = e.GetPosition(GroupDropArea);
        if (!drag.IsActive)
        {
            var distance = drag.Position - drag.Origin;
            if (Math.Abs(distance.X) < GroupDragThreshold && Math.Abs(distance.Y) < GroupDragThreshold)
                return;

            drag.IsActive = true;
            drag.Row.Classes.Set("dragging", true);
            _groupScrollTimer.Start();
        }
        UpdateGroupInsertionLine(drag);
        e.Handled = true;
    }

    private void ReleaseGroupDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (_groupDrag is not { } drag || drag.Pointer != e.Pointer ||
            e.GetCurrentPoint(GroupDropArea).Properties.IsLeftButtonPressed)
            return;

        drag.Position = e.GetPosition(GroupDropArea);
        var position = FindGroupInsertion(drag);
        EndGroupDrag();
        if (position is { } insertion)
        {
            var source = _groupPriority.IndexOf(drag.Group);
            var destination = insertion.Index > source ? insertion.Index - 1 : insertion.Index;
            MoveGroupPriority(drag.Group, destination, "GroupDragHandle");
        }
        e.Handled = true;
    }

    private void CancelLostGroupDrag(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_groupDrag?.Pointer == e.Pointer)
            EndGroupDrag();
    }

    private void EndGroupDrag()
    {
        if (_groupDrag is not { } drag)
            return;

        _groupDrag = null;
        _groupScrollTimer.Stop();
        GroupInsertionLine.IsVisible = false;
        drag.Row.Classes.Set("dragging", false);
        GroupDropArea.ClearValue(CursorProperty);
        if (drag.Pointer.Captured == GroupDropArea)
            drag.Pointer.Capture(null);
    }

    private (int Index, double Y)? FindGroupInsertion(GroupDrag drag)
    {
        if (!drag.IsActive || !new Rect(GroupDropArea.Bounds.Size).Contains(drag.Position))
            return null;

        // Row coordinates within the items control stay stable as the viewport scrolls.
        var offset = GroupScroll.Offset.Y;
        var pointerY = drag.Position.Y + offset;
        var bottom = 0d;
        for (var index = 0; index < _groupPriority.Count; index++)
        {
            if (AutomaticGroups.ContainerFromIndex(index) is not Control row ||
                row.TranslatePoint(default, AutomaticGroups) is not { } top)
                return null;

            if (pointerY < top.Y + row.Bounds.Height / 2)
                return (index, top.Y - offset);
            bottom = top.Y + row.Bounds.Height;
        }
        return (_groupPriority.Count, bottom - offset);
    }

    private void UpdateGroupInsertionLine(GroupDrag drag)
    {
        var insertion = FindGroupInsertion(drag);
        GroupInsertionLine.IsVisible = insertion.HasValue;
        if (insertion is { } target)
        {
            var maxY = Math.Max(0, GroupDropArea.Bounds.Height - GroupInsertionLine.Height);
            GroupInsertionLine.Margin = new Thickness(0, Math.Clamp(target.Y - 1, 0, maxY), 8, 0);
        }
    }

    private void GroupScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_groupDrag is { IsActive: true } drag)
            UpdateGroupInsertionLine(drag);
    }

    private void ScrollWhileDraggingGroup()
    {
        if (_groupDrag is not { } drag || !new Rect(GroupDropArea.Bounds.Size).Contains(drag.Position))
            return;

        var maxOffset = Math.Max(0, GroupScroll.Extent.Height - GroupScroll.Viewport.Height);
        var distanceFromBottom = GroupDropArea.Bounds.Height - drag.Position.Y;
        var delta = Math.Max(0, GroupScrollEdge - distanceFromBottom) - Math.Max(0, GroupScrollEdge - drag.Position.Y);
        GroupScroll.Offset = new Vector(0, Math.Clamp(GroupScroll.Offset.Y + delta / 2, 0, maxOffset));
    }

    private void GroupPriorityKeyDown(object? sender, KeyEventArgs e)
    {
        if (_groupDrag is not null && e.Key == Key.Escape)
        {
            EndGroupDrag();
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down) ||
            e.Source is not Control { DataContext: StartDrawGroup group } source || _groupDrag is not null)
            return;

        var destination = _groupPriority.IndexOf(group) + (e.Key == Key.Up ? -1 : 1);
        MoveGroupPriority(group, destination, source.Name);
        e.Handled = true;
    }

    private void MoveGroupPriority(StartDrawGroup group, int destination, string? focusName)
    {
        var source = _groupPriority.IndexOf(group);
        if (source < 0 || destination < 0 || destination >= _groupPriority.Count || source == destination)
            return;

        _groupPriority.Move(source, destination);
        ResetPreview();
        Dispatcher.UIThread.Post(() =>
        {
            if (AutomaticGroups.ContainerFromIndex(_groupPriority.IndexOf(group)) is not Control row)
                return;

            var focus = row.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == focusName && control.Focusable);
            focus?.Focus();
            row.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private sealed class GroupDrag(StartDrawGroup group, Border row, IPointer pointer, Point origin)
    {
        internal StartDrawGroup Group { get; } = group;
        internal Border Row { get; } = row;
        internal IPointer Pointer { get; } = pointer;
        internal Point Origin { get; } = origin;
        internal Point Position { get; set; } = origin;
        internal bool IsActive { get; set; }
    }
}
