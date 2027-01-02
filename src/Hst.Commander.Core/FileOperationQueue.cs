using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Core;

/// <summary>
///     The copies and moves of the app. Those queued run one at a time in the background, as several at once slow each
///     other down on a disk; one started with the progress dialog runs at once, and stays here when it's sent to the
///     background. A paused or asking operation keeps the following ones waiting, while a waiting one on hold lets them
///     pass. Operations that have stopped stay listed until they are cleared.
/// </summary>
public sealed class FileOperationQueue
{
    /// <summary>Operations done without errors kept in the list, the oldest are removed.</summary>
    private const int MaxCompleted = 20;

    private readonly Lock _lock = new();
    private readonly List<Entry> _entries = [];
    private bool _isClosed;

    /// <summary>The queue of the app.</summary>
    public static FileOperationQueue Default { get; } = new();

    /// <summary>The operations in the order added, without those cleared.</summary>
    public IReadOnlyList<FileOperation> Operations
    {
        get
        {
            lock (_lock)
            {
                return _entries.Where(entry => !entry.IsCleared).Select(entry => entry.Operation).ToList();
            }
        }
    }

    /// <summary>True while operations are running or waiting.</summary>
    public bool IsActive => Operations.Any(operation => !operation.IsFinished);

    /// <summary>
    ///     Short text shown in the menu bar, e.g. "Copy 45%, 2 waiting" or "1 failed"; null when nothing is running,
    ///     waiting or has failed.
    /// </summary>
    public string? StatusText
    {
        get
        {
            var operations = Operations;
            var parts = new List<string>();
            var running = operations.Where(operation => operation.State == FileOperationState.Running).ToList();
            if ((running.FirstOrDefault(operation => operation.Question != null) ?? running.FirstOrDefault()) is
                { } shown)
            {
                parts.Add($"{shown.Title} {char.ToLowerInvariant(shown.StateText[0])}{shown.StateText[1..]}");
            }

            AddCount(running.Count - 1, "more");
            AddCount(operations.Count(operation => operation.State == FileOperationState.Waiting), "waiting");
            AddCount(operations.Count(operation => operation.State == FileOperationState.Failed ||
                                                   operation.SkippedErrors != null), "failed");
            return parts.Count == 0 ? null : string.Join(", ", parts);

            void AddCount(int count, string text)
            {
                if (count > 0)
                {
                    parts.Add($"{count} {text}");
                }
            }
        }
    }

    /// <summary>Question asked before quitting while operations are running or waiting, null when there are none.</summary>
    public string? QuitWarning => Operations.Count(operation => !operation.IsFinished) switch
    {
        0 => null,
        1 => "1 file operation isn't done and will be stopped.",
        var count => $"{count} file operations aren't done and will be stopped."
    };

    /// <summary>Message shown instead of restarting as administrator while <see cref="IsActive" />.</summary>
    public const string RestartMessage =
        "Hst Commander can't be restarted while file operations are running. Wait until they are done or stop them (Ctrl+K).";

    /// <summary>Adds an operation running after those before it, at once when none is running.</summary>
    public void Enqueue(FileOperation operation)
    {
        Add(operation);
        StartNext();
    }

    /// <summary>Adds an operation and runs it at once, also when others are running.</summary>
    public void Start(FileOperation operation)
    {
        Add(operation);
        _ = RunAsync(operation);
    }

    /// <summary>Runs an operation that failed, was stopped or skipped errors again, after those waiting before it.</summary>
    public void Retry(FileOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (operation.Retry())
        {
            StartNext();
        }
    }

    /// <summary>Resumes an operation, starting it when it was on hold and none is running.</summary>
    public void Resume(FileOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        operation.Resume();
        StartNext();
    }

    /// <summary>Removes an operation that has stopped, e.g. one whose result was shown.</summary>
    public void Remove(FileOperation operation)
    {
        lock (_lock)
        {
            _entries.RemoveAll(entry => entry.Operation == operation && operation.IsFinished);
        }
    }

    /// <summary>Removes the operations that have stopped.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            // those whose panes haven't been listed again are removed once they have
            _entries.RemoveAll(entry => entry.Operation.IsFinished && entry.IsListed);
            foreach (var entry in _entries.Where(entry => entry.Operation.IsFinished))
            {
                entry.IsCleared = true;
            }
        }
    }

    /// <summary>
    ///     Paths of the operations that have stopped since the last call, so the panes showing them are listed again.
    ///     Called on the UI thread when the panes can be listed.
    /// </summary>
    public IReadOnlyList<string> TakeChangedPaths()
    {
        lock (_lock)
        {
            var finished = _entries.Where(entry => entry.Operation.IsFinished && !entry.IsListed).ToList();
            foreach (var entry in finished)
            {
                entry.IsListed = true;
            }

            _entries.RemoveAll(entry => entry is { IsCleared: true, IsListed: true });
            var completed = _entries.Where(entry => entry.IsListed && entry.Operation.IsSuccessful).ToList();
            foreach (var entry in completed.Take(completed.Count - MaxCompleted))
            {
                _entries.Remove(entry);
            }

            return finished.SelectMany(entry => entry.Operation.Paths).Distinct().ToList();
        }
    }

    /// <summary>True when one of the paths is the current path of a context, so its pane is listed again.</summary>
    public static bool IsShown(IReadOnlyList<string> paths, NavigationContext context)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(context);

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var currentPath = context.CurrentPath.TrimEnd('/', '\\');
        return paths.Any(path => path.TrimEnd('/', '\\').Equals(currentPath, comparison));
    }

    /// <summary>
    ///     Stops all operations before the app closes and waits until they have, at most for a time: files partly copied
    ///     are deleted and images are flushed. No operations run afterwards. Doesn't need the UI thread.
    /// </summary>
    public async Task CloseAsync(TimeSpan timeout)
    {
        List<Entry> entries;
        lock (_lock)
        {
            _isClosed = true;
            entries = _entries.ToList();
        }

        foreach (var entry in entries)
        {
            entry.Operation.Cancel();
        }

        await Task.WhenAny(Task.WhenAll(entries.Select(entry => entry.Task)), Task.Delay(timeout))
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Creates a copy (F5) or move (F6) of entries of a context to a destination, see
    ///     <see cref="NavigationContext.CopyAsync" /> and <see cref="NavigationContext.MoveAsync" />. The locations are
    ///     captured now, so the panes can go elsewhere before it runs.
    /// </summary>
    public static FileOperation Create(bool isMove, IReadOnlyList<IEntry> entries, NavigationContext source,
        NavigationContext destination, string destinationPath, string filter)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var capturedSource = source.CaptureLocation();
        var capturedDestination = destination.CaptureLocation();
        return new FileOperation(isMove ? "Move" : "Copy", GetDescription(isMove, entries, destinationPath),
            (progress, confirmOverwrite, errorHandler, cancellationToken) => isMove
                ? capturedSource.MoveAsync(entries, capturedDestination, destinationPath, filter, progress,
                    confirmOverwrite, errorHandler, cancellationToken)
                : capturedSource.CopyAsync(entries, capturedDestination, destinationPath, filter, progress,
                    confirmOverwrite, errorHandler, cancellationToken),
            [source.CurrentPath, destinationPath.Trim()]);
    }

    /// <summary>Creates a copy or move of dropped local files, which are disposed when it's done.</summary>
    public static FileOperation Create(bool isMove, DroppedEntries dropped, NavigationContext destination,
        string destinationPath, string filter)
    {
        ArgumentNullException.ThrowIfNull(dropped);
        ArgumentNullException.ThrowIfNull(destination);

        var capturedDestination = destination.CaptureLocation();
        return new FileOperation(isMove ? "Move" : "Copy", GetDescription(isMove, dropped.Entries, destinationPath),
            (progress, confirmOverwrite, errorHandler, cancellationToken) => isMove
                ? dropped.MoveAsync(capturedDestination, destinationPath, filter, progress, confirmOverwrite,
                    errorHandler, cancellationToken)
                : dropped.CopyAsync(capturedDestination, destinationPath, filter, progress, confirmOverwrite,
                    errorHandler, cancellationToken),
            [..dropped.SourcePaths, destinationPath.Trim()], dropped);
    }

    /// <summary>Creates a paste to the location of a context. The paste source is disposed when it's done.</summary>
    public static FileOperation Create(PasteSource source, NavigationContext destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var capturedDestination = destination.CaptureLocation();
        return new FileOperation(source.Title, GetDescription(source.IsMove, source.Entries, destination.CurrentPath),
            (progress, confirmOverwrite, errorHandler, cancellationToken) => source.PasteAsync(capturedDestination,
                progress, confirmOverwrite, errorHandler, cancellationToken),
            [..source.Paths, destination.CurrentPath], source);
    }

    private static string GetDescription(bool isMove, IReadOnlyList<IEntry> entries, string destinationPath) =>
        $"{(isMove ? NavigationContext.GetMoveDescription(entries) : NavigationContext.GetCopyDescription(entries))} " +
        $"to '{destinationPath.Trim()}'";

    private void Add(FileOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        lock (_lock)
        {
            if (_isClosed)
            {
                operation.Cancel();
            }

            _entries.Add(new Entry(operation));
        }
    }

    private void StartNext()
    {
        FileOperation? next;
        lock (_lock)
        {
            next = _isClosed || _entries.Any(entry => entry.Operation.State == FileOperationState.Running)
                ? null
                : _entries.Select(entry => entry.Operation).FirstOrDefault(operation =>
                    operation is { State: FileOperationState.Waiting, IsPaused: false });
            if (next != null)
            {
                // started holding the lock, so another thread finds it running
                Run(next);
            }
        }
    }

    private Task RunAsync(FileOperation operation)
    {
        lock (_lock)
        {
            return _isClosed ? Task.CompletedTask : Run(operation);
        }
    }

    /// <summary>Called holding the lock.</summary>
    private Task Run(FileOperation operation)
    {
        var task = operation.RunAsync();
        if (_entries.Find(entry => entry.Operation == operation) is { } added)
        {
            added.IsListed = false;
            added.Task = task;
        }

        _ = task.ContinueWith(_ => StartNext(), CancellationToken.None, TaskContinuationOptions.None,
            TaskScheduler.Default);
        return task;
    }

    private sealed class Entry(FileOperation operation)
    {
        public FileOperation Operation { get; } = operation;

        public Task Task { get; set; } = Task.CompletedTask;

        /// <summary>True when the panes showing its paths have been listed again after it stopped.</summary>
        public bool IsListed { get; set; }

        public bool IsCleared { get; set; }
    }
}
