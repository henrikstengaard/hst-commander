using Hst.Commander.Core;
using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Tui;

/// <summary>
///     Modal dialog showing the progress of a <see cref="FileOperation" /> with progress bars for the current file and in
///     total, the copy speed and estimated time left, and asking its questions. Pause pauses the operation, Background
///     closes the dialog and lets it continue, and Cancel (or Esc) cancels it; the dialog stays open until it has
///     stopped.
/// </summary>
public sealed class CopyProgressDialog : TuiDialog
{
    private readonly FileOperation _operation;
    private readonly Label _currentLabel;
    private readonly ProgressBar _currentProgressBar;
    private readonly Label _totalLabel;
    private readonly ProgressBar _totalProgressBar;
    private readonly Label _speedLabel;
    private readonly Button _pauseButton;
    private readonly Button _cancelButton;
    private readonly Timer _timer;
    private bool _canClose;
    private bool _isAsking;

    /// <summary>Progress shown in the terminal's tab or taskbar button while the dialog is open.</summary>
    private readonly TaskbarProgressReporter _taskbar = TerminalProgressOutput.CreateReporter();

    /// <param name="operation">Operation already started or waiting in the queue.</param>
    /// <param name="palette">Colors of the dialog.</param>
    public CopyProgressDialog(FileOperation operation, TuiPalette palette)
    {
        _operation = operation;
        Title = operation.Title;
        Width = Dim.Percent(70);
        Height = 13;
        SetScheme(palette.DialogColorScheme);

        // names can have underscores, which aren't hotkeys
        _currentLabel = new Label
        {
            X = 1, Y = 1, Width = Dim.Fill(1), HotKeySpecifier = (System.Text.Rune)0xffff, Text = "Preparing..."
        };
        _currentProgressBar = CreateProgressBar(2);
        _totalLabel = new Label { X = 1, Y = 4, Width = Dim.Fill(1), Text = "Total" };
        _totalProgressBar = CreateProgressBar(5);
        _speedLabel = new Label { X = 1, Y = 7, Width = Dim.Fill(1), Text = string.Empty };

        _pauseButton = new Button { Text = "_Pause" };
        _pauseButton.Accepting += (_, e) =>
        {
            e.Handled = true;
            if (operation.IsPaused)
            {
                FileOperationQueue.Default.Resume(operation);
            }
            else
            {
                operation.Pause();
            }
        };
        var backgroundButton = new Button { Text = "_Background" };
        backgroundButton.Accepting += (_, e) =>
        {
            e.Handled = true;
            CloseDialog();
        };
        _cancelButton = new Button { Text = "Cancel", IsDefault = true };
        _cancelButton.Accepting += (_, e) =>
        {
            e.Handled = true;
            operation.Cancel();
        };
        IsRunningChanging += (_, e) =>
        {
            if (e.NewValue || _canClose)
            {
                return;
            }

            e.Cancel = true;
            operation.Cancel();
        };

        Add(_currentLabel, _currentProgressBar, _totalLabel, _totalProgressBar, _speedLabel);
        if (operation.CanRunInBackground)
        {
            AddButton(_pauseButton);
            AddButton(backgroundButton);
        }

        AddButton(_cancelButton);
        Initialized += (_, _) => _cancelButton.SetFocus();
        _taskbar.Start();
        operation.Changed += OnChanged;
        _timer = new Timer(_ => OnChanged(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(100));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _canClose = true;
            _operation.Changed -= OnChanged;
            _timer.Dispose();
            _taskbar.Dispose();
            if (!_operation.CanRunInBackground)
            {
                _pauseButton.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    /// <summary>Called on any thread.</summary>
    private void OnChanged() => UiThread.PostIfRunning(Update);

    private void CloseDialog()
    {
        _canClose = true;
        _taskbar.Clear();
        TuiApp.App.RequestStop(this);
    }

    private void Update()
    {
        if (_canClose || _isAsking || !IsRunning)
        {
            return;
        }

        if (_operation.IsFinished)
        {
            CloseDialog();
            return;
        }

        ShowProgress();
        if (_operation.Question is not { } question)
        {
            return;
        }

        // the message box runs the main loop, which goes on calling this
        _isAsking = true;
        try
        {
            Ask(question);
        }
        finally
        {
            _isAsking = false;
        }
    }

    /// <summary>Asks the question of the operation. Esc doesn't overwrite, or cancels after an error.</summary>
    private static void Ask(FileOperationQuestion question)
    {
        if (question.Overwrite is { } overwrite)
        {
            question.Answer(TuiMessageBox.Query("Overwrite", overwrite.Message, "_Yes", "_No", "_All") switch
            {
                0 => OverwriteAnswer.Yes,
                2 => OverwriteAnswer.All,
                _ => OverwriteAnswer.No
            });
        }
        else if (question.Error is { } error)
        {
            question.Answer(
                TuiMessageBox.ErrorQuery("Error", error.Message, "_Retry", "_Skip", "Skip _all", "_Cancel") switch
                {
                    0 => CopyErrorAnswer.Retry,
                    1 => CopyErrorAnswer.Skip,
                    2 => CopyErrorAnswer.SkipAll,
                    _ => CopyErrorAnswer.Cancel
                });
        }
    }

    private void ShowProgress()
    {
        var isPaused = _operation.IsPaused;
        _pauseButton.Text = isPaused ? "_Resume" : "_Pause";
        _pauseButton.Enabled = _cancelButton.Enabled = !_operation.IsCancelling;

        if (_operation.Progress is { } progress)
        {
            _taskbar.Report(progress.OverallFraction);
            // cached writes of a disk being written, e.g. of a physical disk, take the place of the current file
            if (progress.DiskWrite is { } diskWrite)
            {
                _currentLabel.Text = diskWrite.Text;
                _currentProgressBar.Fraction = (float)diskWrite.Fraction;
                _speedLabel.Text = $"{diskWrite.SpeedText}, ETA {diskWrite.EtaText}";
                return;
            }

            _currentLabel.Text = progress.CurrentName;
            _currentProgressBar.Fraction = (float)progress.CurrentFraction;
            _totalLabel.Text = $"Total {progress.TotalText}";
            _totalProgressBar.Fraction = (float)progress.TotalFraction;
            _speedLabel.Text = isPaused ? "Paused" : $"{progress.SpeedText}, ETA {progress.EtaText}";
        }

        if (_operation.State == FileOperationState.Waiting)
        {
            _currentLabel.Text = isPaused ? "On hold" : "Waiting for the operations before...";
        }

        if (_operation.IsCancelling)
        {
            _currentLabel.Text = "Cancelling...";
        }

        if (isPaused || _operation.IsCancelling)
        {
            _taskbar.Pause();
        }
    }

    private static ProgressBar CreateProgressBar(int y) => new()
    {
        X = 1,
        Y = y,
        Width = Dim.Fill(1),
        Height = 1,
        ProgressBarStyle = ProgressBarStyle.Continuous,
        ProgressBarFormat = ProgressBarFormat.SimplePlusPercentage
    };
}
