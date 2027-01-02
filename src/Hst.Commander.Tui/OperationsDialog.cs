using System.Collections.ObjectModel;
using Hst.Commander.Core;

namespace Hst.Commander.Tui;

/// <summary>
///     Modal dialog listing the file operations of the <see cref="FileOperationQueue" /> (Ctrl+K), which continue when
///     it's closed. They can be shown (Enter or double-click; also to answer a question), paused, stopped and run again.
/// </summary>
public sealed class OperationsDialog : TuiDialog
{
    private const int MaximumWidth = 110;

    private readonly FileOperationQueue _queue = FileOperationQueue.Default;
    private readonly TuiPalette _palette;
    private readonly ListView _listView;
    private readonly Button _pauseButton;
    private readonly Button _stopButton;
    private readonly Button _retryButton;
    private readonly Button _clearButton;
    private readonly Timer _timer;
    private IReadOnlyList<FileOperation> _operations = [];
    private List<string> _rows = [];
    private bool _isShowing;
    private bool _isDisposed;

    public OperationsDialog(TuiPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        _palette = palette;
        Title = "File operations";
        Width = Math.Min(MaximumWidth, TuiApp.App.Screen.Width - 2);
        Height = Math.Min(18, TuiApp.App.Screen.Height - 2);
        SetScheme(palette.DialogColorScheme);

        _listView = new ListView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(1) };
        _listView.Accepting += (_, e) =>
        {
            e.Handled = true;
            ShowSelected();
        };
        _listView.ValueChanged += (_, _) => UpdateButtons();
        Add(_listView);

        AddOperationButton("S_how", ShowSelected, true);
        _pauseButton = AddOperationButton("_Pause", () => Change(operation =>
        {
            if (operation.IsPaused)
            {
                _queue.Resume(operation);
            }
            else
            {
                operation.Pause();
            }
        }));
        _stopButton = AddOperationButton("_Stop", () => Change(operation => operation.Cancel()));
        _retryButton = AddOperationButton("_Retry", () => Change(_queue.Retry));
        _clearButton = AddOperationButton("_Clear", () =>
        {
            _queue.Clear();
            Update();
        });
        AddOperationButton("Close", () => TuiApp.App.RequestStop(this));

        Update();
        Initialized += (_, _) => _listView.SetFocus();
        _timer = new Timer(_ => UiThread.PostIfRunning(Update), null, TimeSpan.FromMilliseconds(250),
            TimeSpan.FromMilliseconds(250));
    }

    private FileOperation? Selected =>
        _listView.SelectedItem is { } row && row >= 0 && row < _operations.Count ? _operations[row] : null;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _isDisposed = true;
            _timer.Dispose();
        }

        base.Dispose(disposing);
    }

    private Button AddOperationButton(string text, Action action, bool isDefault = false)
    {
        var button = new Button { Text = text, IsDefault = isDefault };
        button.Accepting += (_, e) =>
        {
            e.Handled = true;
            action();
        };
        AddButton(button);
        return button;
    }

    private void Change(Action<FileOperation> change)
    {
        if (Selected is { } operation)
        {
            change(operation);
            Update();
        }
    }

    /// <summary>Lists the operations again when their state has changed, keeping the selected one.</summary>
    private void Update()
    {
        if (_isDisposed || _isShowing)
        {
            return;
        }

        var operations = _queue.Operations;
        var rows = operations.Count == 0
            ? ["There are no file operations"]
            : operations.Select(operation => operation.ListText).ToList();
        if (!rows.SequenceEqual(_rows) || !operations.SequenceEqual(_operations))
        {
            var selected = Selected;
            _operations = operations;
            _rows = rows;
            _listView.SetSource(new ObservableCollection<string>(rows));
            _listView.SelectedItem = Math.Max(0, selected == null ? 0 : operations.ToList().IndexOf(selected));
            _listView.EnsureSelectedItemVisible();
        }

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var operation = Selected;
        _pauseButton.Text = operation is { IsPaused: true } ? "_Resume" : "_Pause";
        _pauseButton.Enabled = _stopButton.Enabled = operation is { IsFinished: false, IsCancelling: false };
        _retryButton.Enabled = operation is { CanRetry: true };
        _clearButton.Enabled = _operations.Any(listed => listed.IsFinished);
    }

    private void ShowSelected()
    {
        if (Selected is not { } operation)
        {
            return;
        }

        _isShowing = true;
        try
        {
            if (operation.HasErrors)
            {
                ErrorBox.ShowNotice(operation.ResultText);
            }
            else if (operation.IsFinished)
            {
                TuiMessageBox.Query(operation.Title, operation.ResultText, "OK");
            }
            else
            {
                using var dialog = new CopyProgressDialog(operation, _palette);
                TuiApp.App.Run(dialog);
            }
        }
        finally
        {
            _isShowing = false;
        }

        Update();
        _listView.SetFocus();
    }
}
