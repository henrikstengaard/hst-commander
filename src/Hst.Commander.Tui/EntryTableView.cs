using System.Text;

namespace Hst.Commander.Tui;

/// <summary>
///     TableView that continues the column dividers below the last entry, shows the scroll position on its right border
///     and raises <see cref="RightClicked" /> for the context menu of the entries and <see cref="HeaderClicked" /> for
///     sorting by a column.
/// </summary>
public sealed class EntryTableView : CursorTableView
{
    private static readonly Rune ScrollThumb = new('█');

    /// <summary>
    ///     Raised when the right mouse button is clicked: the row clicked (null below the entries or on the header) and
    ///     the position on the screen.
    /// </summary>
    public event EventHandler<(int? Row, System.Drawing.Point ScreenPosition)>? RightClicked;

    /// <summary>Raised when a column header is clicked with the left mouse button: the column clicked.</summary>
    public event EventHandler<int>? HeaderClicked;

    /// <summary>Raised when a mouse button is pressed or clicked in the table, e.g. to stop the quick search.</summary>
    public event EventHandler? MousePressed;

    /// <summary>
    ///     Raised when the left mouse button is pressed on a row to toggle its mark: with Ctrl, or without it when
    ///     <see cref="ClickMarks" /> is true (then <see cref="MarkDragged" /> follows while the button is held down). The
    ///     row is the cursor's row already.
    /// </summary>
    public event EventHandler<int>? MarkPressed;

    /// <summary>
    ///     Raised while the left button pressed with <see cref="ClickMarks" /> is held down and the mouse moves: the row
    ///     under the mouse, scrolled into view one row at a time above or below the rows shown.
    /// </summary>
    public event EventHandler<int>? MarkDragged;

    /// <summary>
    ///     Raised when the left mouse button is pressed on a row with Shift to mark the rows from the cursor's row before
    ///     the press to the row pressed, both included. The row pressed is the cursor's row already.
    /// </summary>
    public event EventHandler<(int From, int To)>? RangeMarkPressed;

    /// <summary>
    ///     True when a left click toggles the mark of a row and dragging marks the rows passed (the selection mode
    ///     <see cref="Hst.Commander.Abstractions.PaneSelectionMode.ClickMarks" />, e.g. Directory Opus 4), false when
    ///     Ctrl+click toggles it.
    /// </summary>
    public bool ClickMarks
    {
        get => _clickMarks;
        set
        {
            _clickMarks = value;
            // moves with the button down are reported while marking
            MousePositionTracking = value;
        }
    }

    private bool _clickMarks;

    /// <summary>True from pressing on a row to mark it until the button is released.</summary>
    private bool _marking;

    protected override bool OnMouseEvent(Mouse mouseEvent)
    {
        if (mouseEvent.Flags.HasFlag(MouseFlags.LeftButtonPressed) || mouseEvent.Flags.HasFlag(MouseFlags.LeftButtonClicked) ||
            mouseEvent.Flags.HasFlag(MouseFlags.RightButtonPressed) || mouseEvent.Flags.HasFlag(MouseFlags.RightButtonClicked))
        {
            MousePressed?.Invoke(this, EventArgs.Empty);
        }

        if (HandleMarking(mouseEvent))
        {
            return true;
        }

        if (mouseEvent.Flags.HasFlag(MouseFlags.LeftButtonClicked) && Table != null &&
            ScreenToCell(mouseEvent.Position ?? System.Drawing.Point.Empty, out int? headerColumn) == null &&
            headerColumn is { } column && column >= 0 && column < Table.Columns)
        {
            HeaderClicked?.Invoke(this, column);
            return true;
        }

        if (!mouseEvent.Flags.HasFlag(MouseFlags.RightButtonClicked))
        {
            return base.OnMouseEvent(mouseEvent);
        }

        var position = mouseEvent.Position ?? System.Drawing.Point.Empty;
        var cell = ScreenToCell(position.X, position.Y);
        RightClicked?.Invoke(this, (cell?.Y, mouseEvent.ScreenPosition));
        return true;
    }

    /// <summary>
    ///     Marks with the mouse (see docs/file-operations.md, Marking with the mouse): pressing the left button on a row
    ///     with Ctrl, or without it with <see cref="ClickMarks" />, moves the cursor there and raises
    ///     <see cref="MarkPressed" />; with <see cref="ClickMarks" /> the mouse is grabbed until the button is released, so
    ///     moving above or below the rows shown scrolls, and each move raises <see cref="MarkDragged" />. With Shift, in
    ///     either selection mode, it raises <see cref="RangeMarkPressed" /> from the cursor's row instead. The click
    ///     following the press is handled too, so the table doesn't also select. Double-clicks are left to the table,
    ///     which activates the row.
    /// </summary>
    private bool HandleMarking(Mouse mouseEvent)
    {
        var flags = mouseEvent.Flags;
        if (_marking)
        {
            if (flags.HasFlag(MouseFlags.LeftButtonReleased))
            {
                _marking = false;
                if (TuiApp.App.Mouse.IsGrabbed(this))
                {
                    TuiApp.App.Mouse.UngrabMouse();
                }

                return true;
            }

            if (flags.HasFlag(MouseFlags.LeftButtonPressed) && ClickMarks)
            {
                var row = GetDragRow(mouseEvent.Position ?? System.Drawing.Point.Empty);
                if (row >= 0)
                {
                    SelectedRow = row;
                    EnsureSelectedCellIsVisible();
                    MarkDragged?.Invoke(this, row);
                }

                return true;
            }
        }

        var isRangeClick = flags.HasFlag(MouseFlags.Shift);
        var isMarkClick = ClickMarks || isRangeClick || flags.HasFlag(MouseFlags.Ctrl);
        if (flags.HasFlag(MouseFlags.LeftButtonClicked) && isMarkClick &&
            ScreenToCell(mouseEvent.Position ?? System.Drawing.Point.Empty, out int? _) != null)
        {
            return true;
        }

        if (!flags.HasFlag(MouseFlags.LeftButtonPressed) || !isMarkClick || Table == null ||
            ScreenToCell(mouseEvent.Position ?? System.Drawing.Point.Empty, out int? _) is not { } cell ||
            cell.Y < 0 || cell.Y >= Table.Rows)
        {
            return false;
        }

        SetFocus();
        if (isRangeClick)
        {
            var from = SelectedRow;
            SelectedRow = cell.Y;
            RangeMarkPressed?.Invoke(this, (from, cell.Y));
            return true;
        }

        SelectedRow = cell.Y;
        _marking = true;
        if (ClickMarks)
        {
            TuiApp.App.Mouse.GrabMouse(this);
        }

        MarkPressed?.Invoke(this, cell.Y);
        return true;
    }

    /// <summary>
    ///     Row under the mouse while marking: the row above or below the rows shown when the mouse is above or below them
    ///     (so marking scrolls one row at a time), -1 without rows.
    /// </summary>
    private int GetDragRow(System.Drawing.Point position)
    {
        if (Table == null || Table.Rows == 0)
        {
            return -1;
        }

        var row = position.Y < HeaderHeight
            ? RowOffset - 1
            : position.Y >= Viewport.Height
                ? RowOffset + VisibleRows
                : RowOffset + position.Y - HeaderHeight;
        return Math.Clamp(row, 0, Table.Rows - 1);
    }

    public IReadOnlyList<int> ColumnWidths { get; set; } = [];

    public int HeaderHeight =>
        (Style.ShowHeaders ? 1 : 0) +
        (Style.ShowHorizontalHeaderOverline ? 1 : 0) +
        (Style.ShowHorizontalHeaderUnderline ? 1 : 0);

    public int VisibleRows => Math.Max(1, Viewport.Height - HeaderHeight);

    /// <summary>Returns the x positions of the vertical lines: the left border, between columns and the right border.</summary>
    public IReadOnlyList<int> GetDividerPositions()
    {
        var positions = new List<int> { 0 };
        var x = 0;
        foreach (var width in ColumnWidths)
        {
            x += width + 1;
            positions.Add(Math.Min(x, Viewport.Width - 1));
        }

        return positions;
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        var result = base.OnDrawingContent(context);
        if (Table == null || ColumnWidths.Count == 0 || Viewport.Width <= 0)
        {
            return result;
        }

        SetAttribute(GetAttributeForRole(VisualRole.Normal));
        DrawEmptyRowDividers();
        DrawScrollThumb();
        return result;
    }

    private void DrawEmptyRowDividers()
    {
        var dividers = GetDividerPositions();
        var firstEmptyRow = HeaderHeight + Math.Max(0, (Table?.Rows ?? 0) - RowOffset);
        for (var row = firstEmptyRow; row < Viewport.Height; row++)
        {
            foreach (var x in dividers)
            {
                AddRune(x, row, Glyphs.VLine);
            }
        }
    }

    private void DrawScrollThumb()
    {
        var trackHeight = VisibleRows;
        if (Table == null || Table.Rows <= trackHeight)
        {
            return;
        }

        var thumbHeight = Math.Max(1, trackHeight * trackHeight / Table.Rows);
        var maxOffset = Table.Rows - trackHeight;
        var thumbStart = (int)Math.Round((double)Math.Clamp(RowOffset, 0, maxOffset) / maxOffset * (trackHeight - thumbHeight));
        var x = Viewport.Width - 1;
        for (var row = 0; row < thumbHeight; row++)
        {
            AddRune(x, HeaderHeight + thumbStart + row, ScrollThumb);
        }
    }
}
