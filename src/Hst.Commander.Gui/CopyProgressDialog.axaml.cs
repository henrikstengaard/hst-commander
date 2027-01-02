using Avalonia.Controls;
using Avalonia.Threading;
using Hst.Commander.Core;
using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Gui;

/// <summary>
///     Modal dialog showing the progress of a <see cref="FileOperation" /> with progress bars for the current file and in
///     total, the copy speed and estimated time left. Existing files are confirmed with <see cref="OverwriteDialog" />
///     and errors are retried or skipped with <see cref="CopyErrorDialog" />. Pause pauses the operation, Background
///     closes the dialog and lets it continue, and Cancel (or closing the window) cancels it; the dialog closes when it
///     has stopped.
/// </summary>
public partial class CopyProgressDialog : Window
{
    private readonly FileOperation _operation;
    private readonly DispatcherTimer _timer;
    private bool _canClose;
    private bool _isAsking;

    /// <summary>Progress shown on the taskbar button (Windows) or Dock tile (macOS) while the dialog is open.</summary>
    private TaskbarProgressReporter? _taskbar;

    /// <summary>For the XAML previewer.</summary>
    public CopyProgressDialog() : this(new FileOperation("Copy", string.Empty, (_, _, _, _) => Task.CompletedTask))
    {
    }

    /// <param name="operation">Operation already started or waiting in the queue.</param>
    public CopyProgressDialog(FileOperation operation)
    {
        InitializeComponent();

        _operation = operation;
        Title = operation.Title;
        PauseButton.IsVisible = BackgroundButton.IsVisible = operation.CanRunInBackground;
        PauseButton.Click += (_, _) =>
        {
            if (operation.IsPaused)
            {
                FileOperationQueue.Default.Resume(operation);
            }
            else
            {
                operation.Pause();
            }
        };
        BackgroundButton.Click += (_, _) => CloseDialog();
        CancelButton.Click += (_, _) => operation.Cancel();
        Closing += (_, e) =>
        {
            if (!_canClose)
            {
                e.Cancel = true;
                operation.Cancel();
            }
        };
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => Update());
        Opened += (_, _) =>
        {
            DialogButtons.Focus(CancelButton);
            _taskbar = TaskbarProgress.Create(Owner as TopLevel ?? this);
            _taskbar.Start();
            operation.Changed += OnChanged;
            _timer.Start();
            Update();
        };
        Closed += (_, _) =>
        {
            operation.Changed -= OnChanged;
            _timer.Stop();
            _taskbar?.Dispose();
        };
    }

    /// <summary>Called on any thread.</summary>
    private void OnChanged() => Dispatcher.UIThread.Post(Update);

    private void CloseDialog()
    {
        _canClose = true;
        Close();
    }

    private void Update()
    {
        if (_canClose || _isAsking)
        {
            return;
        }

        if (_operation.IsFinished)
        {
            CloseDialog();
            return;
        }

        ShowProgress();
        if (_operation.Question is { } question)
        {
            _ = AskAsync(question);
        }
    }

    /// <summary>Asks the question of the operation. Closing the dialog doesn't overwrite, or cancels after an error.</summary>
    private async Task AskAsync(FileOperationQuestion question)
    {
        _isAsking = true;
        try
        {
            if (question.Overwrite is { } overwrite)
            {
                question.Answer(await new OverwriteDialog(overwrite.Message).ShowDialog<OverwriteAnswer?>(this) ??
                                OverwriteAnswer.No);
            }
            else if (question.Error is { } error)
            {
                question.Answer(await new CopyErrorDialog(error.Message).ShowDialog<CopyErrorAnswer?>(this) ??
                                CopyErrorAnswer.Cancel);
            }
        }
        finally
        {
            _isAsking = false;
        }

        Update();
    }

    private void ShowProgress()
    {
        var isPaused = _operation.IsPaused;
        PauseButton.Content = isPaused ? "_Resume" : "_Pause";
        PauseButton.IsEnabled = CancelButton.IsEnabled = !_operation.IsCancelling;

        var progress = _operation.Progress;
        if (progress != null)
        {
            _taskbar?.Report(progress.OverallFraction);
            // cached writes of a disk being written, e.g. of a physical disk, take the place of the current file
            if (progress.DiskWrite is { } diskWrite)
            {
                CurrentText.Text = diskWrite.Text;
                CurrentProgressBar.Value = diskWrite.Fraction;
                SpeedText.Text = $"{diskWrite.SpeedText}, ETA {diskWrite.EtaText}";
                return;
            }

            CurrentText.Text = progress.CurrentName;
            CurrentProgressBar.Value = progress.CurrentFraction;
            TotalText.Text = $"Total {progress.TotalText}";
            TotalProgressBar.Value = progress.TotalFraction;
            SpeedText.Text = isPaused ? "Paused" : $"{progress.SpeedText}, ETA {progress.EtaText}";
        }

        if (_operation.State == FileOperationState.Waiting)
        {
            CurrentText.Text = isPaused ? "On hold" : "Waiting for the operations before...";
        }

        if (_operation.IsCancelling)
        {
            CurrentText.Text = "Cancelling...";
        }

        if (isPaused || _operation.IsCancelling)
        {
            _taskbar?.Pause();
        }
    }
}
