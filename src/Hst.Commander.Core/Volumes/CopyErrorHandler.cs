namespace Hst.Commander.Core.Volumes;

/// <summary>Answer to an error while copying or moving, see <see cref="CopyErrorHandler" />.</summary>
public enum CopyErrorAnswer
{
    /// <summary>Try what failed again.</summary>
    Retry,

    /// <summary>Skip what failed and continue with the next entry.</summary>
    Skip,

    /// <summary>Skip this and all following errors without asking.</summary>
    SkipAll,

    /// <summary>Stop copying, keeping the entries copied so far.</summary>
    Cancel
}

/// <summary>An error while copying or moving, which the user is asked about.</summary>
/// <param name="Path">Path of the entry, relative to the directory copied from.</param>
/// <param name="Action">What failed, e.g. "Copying".</param>
/// <param name="Exception">Exception it failed with.</param>
public sealed record CopyErrorRequest(string Path, string Action, Exception Exception)
{
    /// <summary>Message shown in the error dialogs of the front-ends.</summary>
    public string Message => $"{Action} '{Path}' failed:\n\n{Exception.Message}";
}

/// <summary>An error skipped while copying or moving.</summary>
/// <param name="Path">Path of the entry, relative to the directory copied from.</param>
/// <param name="Message">Message of the error.</param>
public sealed record SkippedCopyError(string Path, string Message);

/// <summary>
///     Asks what to do when a part of a copy or move fails, so one entry that can't be copied doesn't stop the others,
///     and keeps the errors skipped to show when it's done. One handler is used for a whole operation, also when it
///     copies from several directories (<see cref="DroppedEntries" />), so skipping all errors applies to all of them.
/// </summary>
/// <param name="ask">Asks the user, called from the thread copying.</param>
public sealed class CopyErrorHandler(Func<CopyErrorRequest, CancellationToken, Task<CopyErrorAnswer>> ask)
{
    /// <summary>Errors listed in <see cref="Summary" />, so it fits in a dialog, also in a small terminal.</summary>
    private const int MaxSummaryErrors = 5;

    private const int MaxSummaryPathLength = 60;

    private readonly List<SkippedCopyError> _skippedErrors = [];
    private bool _skipAll;

    /// <summary>True when the user answered cancel.</summary>
    internal bool IsCancelled { get; private set; }

    /// <summary>The errors skipped so far.</summary>
    public IReadOnlyList<SkippedCopyError> SkippedErrors => _skippedErrors;

    /// <summary>
    ///     Message about the errors skipped, with the first of them, shown when the copy is done; null when none were
    ///     skipped. All of them are in the error log.
    /// </summary>
    public string? Summary
    {
        get
        {
            if (_skippedErrors.Count == 0)
            {
                return null;
            }

            var lines = _skippedErrors
                .Take(MaxSummaryErrors)
                .Select(error => $"{PathText.Shorten(error.Path, MaxSummaryPathLength)}: {error.Message}")
                .ToList();
            if (_skippedErrors.Count > MaxSummaryErrors)
            {
                lines.Add($"... and {_skippedErrors.Count - MaxSummaryErrors} more, see the error log");
            }

            var title = _skippedErrors.Count == 1 ? "1 error was skipped:" : $"{_skippedErrors.Count} errors were skipped:";
            return $"{title}\n\n{string.Join('\n', lines)}";
        }
    }

    /// <summary>
    ///     Runs a part of a copy and asks what to do when it fails, running it again when the answer is retry. Returns
    ///     false when it's skipped and throws <see cref="OperationCanceledException" /> when the answer is cancel.
    ///     Without a handler, and when the copy is being cancelled, the exception is thrown. The action must be able
    ///     to run again after failing, and not hold locks the user interface waits for, as asking waits for the user.
    /// </summary>
    internal static async Task<bool> TryAsync(CopyErrorHandler? handler, string path, string action, Func<Task> run,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            Exception error;
            try
            {
                await run();
                return true;
            }
            catch (Exception exception) when (handler != null && !cancellationToken.IsCancellationRequested)
            {
                // volumes and plugins throw exceptions of their own, e.g. of an FTP client or an archive reader, and
                // a request timing out may throw OperationCanceledException without the copy being cancelled
                error = exception;
            }

            if (!await handler.ShouldRetryAsync(new CopyErrorRequest(path, action, error), cancellationToken))
            {
                return false;
            }
        }
    }

    private async Task<bool> ShouldRetryAsync(CopyErrorRequest request, CancellationToken cancellationToken)
    {
        var isAsked = !_skipAll;
        if (isAsked)
        {
            switch (await ask(request, cancellationToken))
            {
                case CopyErrorAnswer.Retry:
                    cancellationToken.ThrowIfCancellationRequested();
                    return true;
                case CopyErrorAnswer.Cancel:
                    IsCancelled = true;
                    throw new OperationCanceledException("Cancelled after an error", request.Exception);
                case CopyErrorAnswer.SkipAll:
                    _skipAll = true;
                    break;
            }
        }

        // without the stack trace when not asked, as there can be as many errors as files
        ErrorLog.Error($"Skipped: {request.Action} '{request.Path}' failed: {request.Exception.Message}",
            isAsked ? request.Exception : null);
        _skippedErrors.Add(new SkippedCopyError(request.Path, request.Exception.Message));
        return false;
    }
}
