using Avalonia.Controls;
using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Gui;

/// <summary>
///     Modal dialog asking whether to retry, skip or cancel when a part of a copy or move fails. The dialog returns the
///     answer, or null when closed, which is treated as cancel.
/// </summary>
public partial class CopyErrorDialog : Window
{
    public CopyErrorDialog() : this(string.Empty)
    {
    }

    public CopyErrorDialog(string message)
    {
        InitializeComponent();
        MessageText.Text = message;
        RetryButton.Click += (_, _) => Close(CopyErrorAnswer.Retry);
        SkipButton.Click += (_, _) => Close(CopyErrorAnswer.Skip);
        SkipAllButton.Click += (_, _) => Close(CopyErrorAnswer.SkipAll);
        CancelButton.Click += (_, _) => Close(CopyErrorAnswer.Cancel);
        Opened += (_, _) => DialogButtons.Focus(RetryButton);
    }
}
