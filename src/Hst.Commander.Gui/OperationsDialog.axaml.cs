using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Hst.Commander.Core;

namespace Hst.Commander.Gui;

/// <summary>
///     Modal dialog listing the file operations of the <see cref="FileOperationQueue" /> (Ctrl+K), which continue when
///     it's closed. They can be shown (Enter or double-click; also to answer a question), paused, stopped and run again.
/// </summary>
public partial class OperationsDialog : Window
{
    private readonly FileOperationQueue _queue = FileOperationQueue.Default;
    private IReadOnlyList<FileOperation> _operations = [];
    private List<Row> _rows = [];

    public OperationsDialog()
    {
        InitializeComponent();

        ShowButton.Click += async (_, _) => await ShowSelectedAsync();
        OperationsList.DoubleTapped += async (_, _) => await ShowSelectedAsync();
        // the focused row handles Enter itself, so it doesn't reach the default button
        OperationsList.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.None })
            {
                e.Handled = true;
                await ShowSelectedAsync();
            }
        }, RoutingStrategies.Tunnel);
        OperationsList.SelectionChanged += (_, _) => UpdateButtons();
        PauseButton.Click += (_, _) => Change(operation =>
        {
            if (operation.IsPaused)
            {
                _queue.Resume(operation);
            }
            else
            {
                operation.Pause();
            }
        });
        StopButton.Click += (_, _) => Change(operation => operation.Cancel());
        RetryButton.Click += (_, _) => Change(_queue.Retry);
        ClearButton.Click += (_, _) =>
        {
            _queue.Clear();
            Update();
        };
        CloseButton.Click += (_, _) => Close();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => Update());
        Opened += (_, _) =>
        {
            Update();
            timer.Start();
            FocusList();
        };
        Closed += (_, _) => timer.Stop();
    }

    private FileOperation? Selected =>
        OperationsList.SelectedIndex is var index && index >= 0 && index < _operations.Count
            ? _operations[index]
            : null;

    private void Change(Action<FileOperation> change)
    {
        if (Selected is { } operation)
        {
            change(operation);
            Update();
        }
    }

    /// <summary>Shows the state of the operations, keeping the rows, so the selection and focus stay.</summary>
    private void Update()
    {
        var operations = _queue.Operations.ToList();
        if (!operations.SequenceEqual(_operations))
        {
            var selected = Selected;
            _operations = operations;
            _rows = operations.Select(operation => new Row(operation)).ToList();
            OperationsList.ItemsSource = _rows.Select(row => row.Control).ToList();
            var index = selected == null ? -1 : operations.IndexOf(selected);
            OperationsList.SelectedIndex = index >= 0 ? index : operations.Count > 0 ? 0 : -1;
            if (IsActive)
            {
                FocusList();
            }
        }

        foreach (var row in _rows)
        {
            row.Update();
        }

        EmptyText.IsVisible = operations.Count == 0;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var operation = Selected;
        ShowButton.IsEnabled = operation != null;
        PauseButton.IsEnabled = StopButton.IsEnabled = operation is { IsFinished: false, IsCancelling: false };
        PauseButton.Content = operation is { IsPaused: true } ? "_Resume" : "_Pause";
        RetryButton.IsEnabled = operation is { CanRetry: true };
        ClearButton.IsEnabled = _operations.Any(listed => listed.IsFinished);
    }

    private async Task ShowSelectedAsync()
    {
        if (Selected is not { } operation)
        {
            return;
        }

        if (operation.IsFinished)
        {
            await (operation.HasErrors
                ? ErrorDialog.Notice(operation.ResultText)
                : ErrorDialog.Information(operation.Title, operation.ResultText)).ShowDialog(this);
        }
        else
        {
            await new CopyProgressDialog(operation).ShowDialog(this);
        }

        Update();
        FocusList();
    }

    /// <summary>Focuses the selected row, as Up and Down go from the focused row, not from the list.</summary>
    private void FocusList()
    {
        OperationsList.UpdateLayout();
        if (OperationsList.ContainerFromIndex(OperationsList.SelectedIndex) is { } container)
        {
            container.Focus(NavigationMethod.Tab);
        }
        else
        {
            OperationsList.Focus();
        }
    }

    /// <summary>Row of an operation: its state and description.</summary>
    private sealed class Row
    {
        private readonly FileOperation _operation;
        private readonly TextBlock _stateText = new() { Width = 110, FontWeight = FontWeight.Bold };

        public Row(FileOperation operation)
        {
            _operation = operation;
            DockPanel.SetDock(_stateText, Dock.Left);
            var description = new TextBlock
            {
                Text = operation.Description, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(description, operation.Description);
            Control = new DockPanel { Children = { _stateText, description } };
            Update();
        }

        public Control Control { get; }

        public void Update() => _stateText.Text = _operation.StateText;
    }
}
