using System;
using Retromind.Helpers;
using Retromind.Services;

namespace Retromind.ViewModels;

public partial class BigModeViewModel
{
    internal GamepadService.GamepadDirection? SelectionDirection { get; private set; }
    private object? _gridNavigationOwner;
    private int _gridColumns;
    private int _gridPageRows;
    private int? _gridPreferredColumn;
    private bool _movingGridSelection;

    internal void SetGridNavigation(object owner, int columns, int pageRows)
    {
        if (!ReferenceEquals(_gridNavigationOwner, owner) || _gridColumns != columns)
            _gridPreferredColumn = null;
        _gridNavigationOwner = owner;
        _gridColumns = columns;
        _gridPageRows = pageRows;
    }

    internal void ClearGridNavigation(object? owner)
    {
        if (owner != null && !ReferenceEquals(_gridNavigationOwner, owner))
            return;
        _gridNavigationOwner = null;
        _gridPreferredColumn = null;
    }

    private bool MoveGridSelection(GamepadService.GamepadDirection direction, TimeSpan held, bool page = false)
    {
        if (_gridNavigationOwner == null)
            return false;

        FlushNavigationChanges();
        if (_gridNavigationOwner == null)
            return false;

        var frame = _navigation.Current;
        var count = frame.Entries.Count;
        var current = frame.SelectedIndex;
        if (count == 0)
            return false;

        var vertical = direction is GamepadService.GamepadDirection.Up or GamepadService.GamepadDirection.Down;
        var sign = direction is GamepadService.GamepadDirection.Up or GamepadService.GamepadDirection.Left ? -1 : 1;
        var rows = (count - 1) / _gridColumns + 1;
        var step = page
            ? _gridPageRows * (BigModeScrollProfile.GetStep(held, rows, page: true) / BigModeScrollProfile.PageSize)
            : BigModeScrollProfile.GetStep(held, vertical ? rows : _gridColumns, page: false);
        var target = GetGridTargetIndex(current, count, _gridColumns, vertical, sign * step, ref _gridPreferredColumn);
        if (target == current)
            return false;

        _movingGridSelection = true;
        try { return SelectInDirection(target, direction); }
        finally { _movingGridSelection = false; }
    }

    private bool SelectInDirection(int index, GamepadService.GamepadDirection direction)
    {
        SelectionDirection = direction;
        try { return _navigation.TrySelect(index); }
        finally { SelectionDirection = null; }
    }

    internal void SelectFromGrid(int index)
    {
        var current = SelectedEntryIndex;
        if (current < 0 || _gridNavigationOwner == null)
        {
            SelectedEntryIndex = index;
            return;
        }

        var columnDelta = index % _gridColumns - current % _gridColumns;
        var rowDelta = index / _gridColumns - current / _gridColumns;
        if (columnDelta == 0 && rowDelta == 0) return;
        var direction = Math.Abs(rowDelta) >= Math.Abs(columnDelta)
            ? rowDelta < 0 ? GamepadService.GamepadDirection.Up : GamepadService.GamepadDirection.Down
            : columnDelta < 0 ? GamepadService.GamepadDirection.Left : GamepadService.GamepadDirection.Right;
        SelectInDirection(index, direction);
    }

    internal static int GetGridTargetIndex(
        int current, int count, int columns, bool vertical, int distance, ref int? preferredColumn)
    {
        if (count == 0)
            return -1;
        if (current < 0)
            return 0;

        var row = current / columns;
        if (!vertical)
        {
            preferredColumn = null;
            var first = row * columns;
            return (int)Math.Clamp((long)current + distance, first, first + Math.Min(columns, count - first) - 1);
        }

        preferredColumn ??= current % columns;
        var targetRow = (int)Math.Clamp((long)row + distance, 0, (count - 1) / columns);
        var targetStart = targetRow * columns;
        return targetStart + Math.Min(preferredColumn.Value, Math.Min(columns, count - targetStart) - 1);
    }
}
