using System.Diagnostics;

namespace Hst.Commander.Abstractions;

/// <summary>Entry to add to a volume created with an <see cref="IContentVolumeCreator" />.</summary>
/// <param name="Directory">
/// Path components of the directory of the entry, relative to the directory of the entries the volume is created from.
/// </param>
/// <param name="Entry">The entry.</param>
public sealed record VolumeCreatorItem(IReadOnlyList<string> Directory, IEntry Entry)
{
    public bool IsDirectory => Entry.Type == EntryType.Container;

    /// <summary>Path components of the entry, with its name last.</summary>
    public IReadOnlyList<string> Path => [..Directory, Entry.Name];
}

/// <summary>
/// Reads the entries an <see cref="IContentVolumeCreator" /> fills a volume with, for creators adding them one after the
/// other (e.g. to an archive): lists them with everything in them, opens the files and reports the progress while they
/// are read (plugin API 1.9).
/// </summary>
/// <param name="source">Source volume given to the creator.</param>
/// <param name="progress">Receives the progress, at most every 100 ms and when a file is started or done.</param>
/// <param name="cancellationToken">Stops listing and reading, also for synchronous reads of opened files.</param>
public sealed class VolumeCreatorSource(IVolume source, IProgress<VolumeCreatorProgress>? progress,
    CancellationToken cancellationToken)
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);

    private readonly List<string> _directory = [];
    private VolumeCreatorItem? _currentItem;
    private long _currentBytes;
    private long _completedBytes;
    private long _totalBytes;
    private int _completedItems;
    private int _totalItems;
    private long _lastReport;

    /// <summary>
    /// Lists entries of the source volume's current directory and everything in them. A directory comes before the
    /// entries in it. Files are in the order the source reads them fastest, after all directories, when it has one
    /// (<see cref="IVolume.GetReadOrder" />).
    /// </summary>
    public async Task<IReadOnlyList<VolumeCreatorItem>> ListAsync(IReadOnlyList<IEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var items = new List<(VolumeCreatorItem Item, long? ReadOrder)>();
        await AddAsync([], entries, items);
        var files = items.Where(item => !item.Item.IsDirectory).ToList();
        _totalItems = files.Count;
        _totalBytes = files.Sum(file => Math.Max(0, file.Item.Entry.Size ?? 0));

        return (files.All(file => file.ReadOrder == null)
                ? items
                : items.Where(item => item.Item.IsDirectory)
                    .Concat(files.OrderBy(file => file.ReadOrder ?? long.MaxValue)))
            .Select(item => item.Item)
            .ToList();
    }

    /// <summary>
    /// Opens a file as a seekable stream, a temporary copy when the source's stream isn't seekable. Dispose it before
    /// opening the next file.
    /// </summary>
    public async Task<Stream> OpenReadAsync(VolumeCreatorItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();

        _currentItem = item;
        _currentBytes = 0;
        Report(true);

        await ChangeDirectoryAsync(item.Directory);
        var stream = await source.OpenRead(item.Entry.Name, cancellationToken);
        if (stream.CanSeek)
        {
            return new SourceStream(this, stream, cancellationToken);
        }

        await using (stream)
        {
            var temporaryStream = new FileStream(System.IO.Path.GetTempFileName(), FileMode.Create,
                FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            try
            {
                var buffer = new byte[81920];
                int bytesRead;
                while ((bytesRead = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await temporaryStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    SetCurrentBytes(temporaryStream.Position);
                }

                temporaryStream.Position = 0;
                return new SourceStream(this, temporaryStream, cancellationToken);
            }
            catch
            {
                await temporaryStream.DisposeAsync();
                throw;
            }
        }
    }

    private async Task AddAsync(IReadOnlyList<string> directory, IReadOnlyList<IEntry> entries,
        List<(VolumeCreatorItem Item, long? ReadOrder)> items)
    {
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Name.Equals(Paths.Parent, StringComparison.Ordinal))
            {
                continue;
            }

            var item = new VolumeCreatorItem(directory, entry);
            if (!item.IsDirectory)
            {
                items.Add((item, source.GetReadOrder(entry.Name)));
                continue;
            }

            items.Add((item, null));
            await source.ChangeDirectory([entry.Name], cancellationToken);
            var childEntries = new List<IEntry>();
            await foreach (var childEntry in source.ListEntries(cancellationToken))
            {
                childEntries.Add(childEntry);
            }

            await AddAsync(item.Path, childEntries, items);
            await source.ChangeDirectory([Paths.Parent], cancellationToken);
        }
    }

    private async Task ChangeDirectoryAsync(IReadOnlyList<string> directory)
    {
        if (_directory.SequenceEqual(directory))
        {
            return;
        }

        var common = _directory.Zip(directory).TakeWhile(pair => pair.First == pair.Second).Count();
        await source.ChangeDirectory(
            [..Enumerable.Repeat(Paths.Parent, _directory.Count - common), ..directory.Skip(common)],
            cancellationToken);
        _directory.Clear();
        _directory.AddRange(directory);
    }

    /// <summary>Bytes read of the current file; a file read again doesn't count twice.</summary>
    private void SetCurrentBytes(long bytes)
    {
        if (bytes <= _currentBytes)
        {
            return;
        }

        _completedBytes += bytes - _currentBytes;
        _currentBytes = bytes;
        Report(false);
    }

    private void CompleteItem()
    {
        _completedItems++;
        Report(true);
    }

    private void Report(bool force)
    {
        if (progress == null || _currentItem == null ||
            (!force && Stopwatch.GetElapsedTime(_lastReport) < ReportInterval))
        {
            return;
        }

        _lastReport = Stopwatch.GetTimestamp();
        progress.Report(new VolumeCreatorProgress(_currentItem.Entry.Name, _currentBytes,
            Math.Max(_currentItem.Entry.Size ?? 0, _currentBytes), _completedBytes,
            Math.Max(_totalBytes, _completedBytes), _completedItems, _totalItems));
    }

    /// <summary>Stream of a file reporting what is read and stopping when cancelled.</summary>
    private sealed class SourceStream(VolumeCreatorSource owner, Stream stream, CancellationToken cancellationToken)
        : Stream
    {
        private bool _disposed;

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => stream.Length;

        public override long Position
        {
            get => stream.Position;
            set => stream.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Completed(stream.Read(buffer, offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Completed(stream.Read(buffer));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Completed(await stream.ReadAsync(buffer, token));
        }

        private int Completed(int bytesRead)
        {
            owner.SetCurrentBytes(stream.Position);
            return bytesRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                stream.Dispose();
                owner.CompleteItem();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                await stream.DisposeAsync();
                owner.CompleteItem();
            }

            GC.SuppressFinalize(this);
        }
    }
}
