using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Core;

/// <summary>State of a <see cref="FileOperation" />.</summary>
public enum FileOperationState
{
    /// <summary>Waiting in the <see cref="FileOperationQueue" /> for the operation before it.</summary>
    Waiting,

    /// <summary>Running, also while it's paused or waits for an answer.</summary>
    Running,

    /// <summary>Done, perhaps with errors skipped.</summary>
    Completed,

    /// <summary>Stopped by an error, see <see cref="FileOperation.Exception" />.</summary>
    Failed,

    /// <summary>Stopped by the user.</summary>
    Cancelled
}

/// <summary>
///     Work of a <see cref="FileOperation" />, run on the thread pool with the progress, the overwrite confirmation, the
///     error handler and the cancellation token to use.
/// </summary>
public delegate Task FileOperationWork(IProgress<CopyProgress> progress,
    Func<OverwriteRequest, CancellationToken, Task<OverwriteAnswer>> confirmOverwrite, CopyErrorHandler errorHandler,
    CancellationToken cancellationToken);

/// <summary>
///     A copy or move run in the background, which the front-ends show in the progress dialog or leave running in the
///     <see cref="FileOperationQueue" />. It never waits for a UI thread or shows anything itself: the front-ends read
///     its state, e.g. with a timer, and answer its <see cref="Question" />. All members can be used from any thread.
/// </summary>
/// <param name="title">What it does, "Copy" or "Move".</param>
/// <param name="description">Description, e.g. "Copy 3 entries to 'c:\temp'".</param>
/// <param name="work">The work, run again by <see cref="Retry" />.</param>
/// <param name="paths">Paths of the directories changed or read, whose panes are listed again when it's done.</param>
/// <param name="resources">Disposed when the operation has stopped the first time, e.g. a paste source.</param>
public sealed class FileOperation(string title, string description, FileOperationWork work,
    IReadOnlyList<string>? paths = null, IDisposable? resources = null)
{
    private static readonly AsyncLocal<FileOperation?> CurrentOperation = new();

    private readonly Lock _lock = new();
    private CancellationTokenSource _cancellation = new();
    private TaskCompletionSource? _pause;
    private FileOperationQuestion? _question;
    private CopyProgress? _progress;
    private IDisposable? _resources = resources;

    /// <summary>The operation the calling code runs in, null outside an operation.</summary>
    internal static FileOperation? Current => CurrentOperation.Value;

    public string Title { get; } = title;

    public string Description { get; } = description;

    /// <summary>Paths of the directories changed or read.</summary>
    public IReadOnlyList<string> Paths { get; } = paths ?? [];

    /// <summary>
    ///     True when it can be paused and continue in the background, false for work that needs the pane to stay where it
    ///     is, e.g. creating a volume.
    /// </summary>
    public bool CanRunInBackground { get; init; } = true;

    public FileOperationState State { get; private set; }

    public bool IsFinished => State is not (FileOperationState.Waiting or FileOperationState.Running);

    /// <summary>True while paused: a running one stops at the next block or entry, a waiting one isn't started.</summary>
    public bool IsPaused => Volatile.Read(ref _pause) != null;

    public bool IsCancelling { get; private set; }

    /// <summary>True when run again by <see cref="Retry" />.</summary>
    internal bool IsRetry { get; private set; }

    /// <summary>The last progress reported, null before the first.</summary>
    public CopyProgress? Progress => Volatile.Read(ref _progress);

    /// <summary>The question the operation waits for an answer to, null when it doesn't.</summary>
    /// <remarks>Null as soon as it's answered, also before the operation goes on, so it isn't asked twice.</remarks>
    public FileOperationQuestion? Question =>
        Volatile.Read(ref _question) is { IsAnswered: false } question ? question : null;

    /// <summary>Exception it failed or was cancelled with, null otherwise.</summary>
    public Exception? Exception { get; private set; }

    /// <summary>The errors skipped, null when there are none; see <see cref="CopyErrorHandler.Summary" />.</summary>
    public string? SkippedErrors { get; private set; }

    /// <summary>True when completed without skipping errors.</summary>
    public bool IsSuccessful => State == FileOperationState.Completed && SkippedErrors == null;

    /// <summary>True when it has stopped without doing everything, so it can be run again.</summary>
    public bool CanRetry => IsFinished && !IsSuccessful;

    /// <summary>
    ///     Raised on any thread when the state or <see cref="Question" /> has changed, so dialogs needn't wait for their
    ///     next timer.
    /// </summary>
    public event Action? Changed;

    /// <summary>State shown in the list of operations, e.g. "45%", "Paused" or "Failed".</summary>
    public string StateText => State switch
    {
        FileOperationState.Waiting => IsPaused ? "On hold" : "Waiting",
        FileOperationState.Running when IsCancelling => "Stopping",
        FileOperationState.Running when Question != null => "Needs answer",
        FileOperationState.Running when IsPaused => $"Paused {PercentText}",
        FileOperationState.Running => PercentText,
        FileOperationState.Completed => SkippedErrors == null ? "Done" : "Errors",
        FileOperationState.Failed => "Failed",
        _ => "Stopped"
    };

    /// <summary>Row in the list of operations, e.g. "45%           Copy 3 entries to 'c:\temp'".</summary>
    public string ListText => $"{StateText,-13} {Description}";

    /// <summary>True when it failed or skipped errors.</summary>
    public bool HasErrors => State == FileOperationState.Failed || SkippedErrors != null;

    /// <summary>What happened, shown when a stopped operation is opened in the list.</summary>
    public string ResultText
    {
        get
        {
            var text = State switch
            {
                FileOperationState.Failed => $"{Description} failed:\n\n{Exception?.Message}",
                FileOperationState.Cancelled => $"{Description} was stopped.",
                _ => $"{Description} is done."
            };
            return SkippedErrors == null ? text : $"{text}\n\n{SkippedErrors}";
        }
    }

    private string PercentText => $"{Math.Floor(Math.Clamp(Progress?.OverallFraction ?? 0, 0, 1) * 100):0}%";

    /// <summary>
    ///     Pauses between blocks and entries, so no lock of a shared image is held. Files being copied stay open.
    /// </summary>
    public void Pause()
    {
        lock (_lock)
        {
            if (!CanRunInBackground || IsFinished || IsCancelling)
            {
                return;
            }

            _pause ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        Changed?.Invoke();
    }

    public void Resume()
    {
        TaskCompletionSource? pause;
        lock (_lock)
        {
            pause = _pause;
            _pause = null;
        }

        pause?.TrySetResult();
        Changed?.Invoke();
    }

    /// <summary>Stops the operation, also while it's paused, waiting or asking.</summary>
    public void Cancel()
    {
        CancellationTokenSource cancellation;
        lock (_lock)
        {
            if (IsFinished || IsCancelling)
            {
                return;
            }

            if (State == FileOperationState.Waiting)
            {
                Finish(FileOperationState.Cancelled, null, null);
            }
            else
            {
                IsCancelling = true;
            }

            cancellation = _cancellation;
        }

        cancellation.Cancel();
        if (IsFinished)
        {
            DisposeResources();
        }

        Changed?.Invoke();
    }

    /// <summary>
    ///     Makes an operation that has stopped ready to run again from the start: files copied before are asked about like
    ///     other existing files, and entries moved before are left out.
    /// </summary>
    internal bool Retry()
    {
        lock (_lock)
        {
            if (!CanRetry)
            {
                return false;
            }

            _cancellation = new CancellationTokenSource();
            IsRetry = true;
            Exception = null;
            SkippedErrors = null;
            Volatile.Write(ref _progress, null);
            State = FileOperationState.Waiting;
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    ///     Runs the work on the thread pool. Never throws: the error is in <see cref="Exception" />. Does nothing when it
    ///     isn't waiting, e.g. cancelled before it was started.
    /// </summary>
    public Task RunAsync()
    {
        CancellationToken cancellationToken;
        lock (_lock)
        {
            if (State != FileOperationState.Waiting)
            {
                return Task.CompletedTask;
            }

            State = FileOperationState.Running;
            cancellationToken = _cancellation.Token;
        }

        Changed?.Invoke();
        return Task.Run(() => RunWorkAsync(cancellationToken));
    }

    /// <summary>Waits while the operation the calling code runs in is paused; does nothing outside an operation.</summary>
    internal static Task WaitWhilePausedAsync(CancellationToken cancellationToken) =>
        Current is { _pause: { } pause } ? pause.Task.WaitAsync(cancellationToken) : Task.CompletedTask;

    private async Task RunWorkAsync(CancellationToken cancellationToken)
    {
        CurrentOperation.Value = this;
        var errorHandler = new CopyErrorHandler(AskAsync);
        var state = FileOperationState.Completed;
        Exception? error = null;
        try
        {
            await WaitWhilePausedAsync(cancellationToken);
            await work(new LastProgress(this), AskAsync, errorHandler, cancellationToken);
        }
        catch (Exception exception)
        {
            // a request timing out may throw OperationCanceledException too; the error handler throws it when the user
            // answers cancel
            error = exception;
            state = exception is OperationCanceledException &&
                    (cancellationToken.IsCancellationRequested || errorHandler.IsCancelled)
                ? FileOperationState.Cancelled
                : FileOperationState.Failed;
        }

        // before it's finished, so nothing uses the resources when the front-end goes on
        DisposeResources();
        lock (_lock)
        {
            Finish(state, error, errorHandler.Summary);
        }

        Changed?.Invoke();
    }

    /// <summary>Called holding the lock.</summary>
    private void Finish(FileOperationState state, Exception? exception, string? skippedErrors)
    {
        Exception = exception;
        SkippedErrors = skippedErrors;
        IsCancelling = false;
        _pause?.TrySetResult();
        _pause = null;
        // last, as the other members are read when it's finished
        State = state;
    }

    private void DisposeResources() => Interlocked.Exchange(ref _resources, null)?.Dispose();

    private async Task<OverwriteAnswer> AskAsync(OverwriteRequest request, CancellationToken cancellationToken)
    {
        var question = new FileOperationQuestion(request, null);
        await AskAsync(question, cancellationToken);
        return question.OverwriteAnswer;
    }

    private async Task<CopyErrorAnswer> AskAsync(CopyErrorRequest request, CancellationToken cancellationToken)
    {
        var question = new FileOperationQuestion(null, request);
        await AskAsync(question, cancellationToken);
        return question.ErrorAnswer;
    }

    private async Task AskAsync(FileOperationQuestion question, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _question, question);
        Changed?.Invoke();
        try
        {
            await question.Answered.WaitAsync(cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _question, null);
            Changed?.Invoke();
        }
    }

    /// <summary>Keeps the last progress, on the thread reporting it.</summary>
    private sealed class LastProgress(FileOperation operation) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value) => Volatile.Write(ref operation._progress, value);
    }
}

/// <summary>
///     A question a <see cref="FileOperation" /> waits for an answer to: whether to overwrite an existing file
///     (<see cref="Overwrite" />) or what to do about an error (<see cref="Error" />).
/// </summary>
public sealed class FileOperationQuestion
{
    private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _isAnswered;

    internal FileOperationQuestion(OverwriteRequest? overwrite, CopyErrorRequest? error)
    {
        Overwrite = overwrite;
        Error = error;
    }

    public OverwriteRequest? Overwrite { get; }

    public CopyErrorRequest? Error { get; }

    internal Task Answered => _answered.Task;

    internal bool IsAnswered => Volatile.Read(ref _isAnswered) != 0;

    internal OverwriteAnswer OverwriteAnswer { get; private set; } = OverwriteAnswer.No;

    internal CopyErrorAnswer ErrorAnswer { get; private set; } = CopyErrorAnswer.Cancel;

    /// <summary>Answers the question; only the first answer counts.</summary>
    public void Answer(OverwriteAnswer answer)
    {
        if (Interlocked.Exchange(ref _isAnswered, 1) == 0)
        {
            OverwriteAnswer = answer;
            _answered.TrySetResult();
        }
    }

    /// <inheritdoc cref="Answer(OverwriteAnswer)" />
    public void Answer(CopyErrorAnswer answer)
    {
        if (Interlocked.Exchange(ref _isAnswered, 1) == 0)
        {
            ErrorAnswer = answer;
            _answered.TrySetResult();
        }
    }
}
