using Hst.Commander.Abstractions;

namespace Hst.Commander.Core.Volumes;

/// <summary>An empty directory keeping the UAE metadata files written to it in memory.</summary>
internal sealed class MetadataFileVolume : IVolume
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The files written, by name.</summary>
    public IEnumerable<(string Name, byte[] Contents)> Files => _files.Select(pair => (pair.Key, pair.Value));

    public string Name => string.Empty;

    public IReadOnlyList<string> CurrentPathComponents => [];

    public IAsyncEnumerable<IEntry> ListEntries(CancellationToken cancellationToken = default) =>
        AsyncEnumerable.Empty<IEntry>();

    public Task ChangeDirectory(IEnumerable<string> pathComponents,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Stream> OpenRead(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream>(new MemoryStream(_files[name], false));

    public Task<Stream> OpenWrite(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream>(new MetadataFileStream(contents => _files[name] = contents));

    public Task CreateContainer(string name, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task Delete(string name, CancellationToken cancellationToken = default)
    {
        _files.Remove(name);
        return Task.CompletedTask;
    }

    public Task Rename(string name, string newName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task SetModifiedDate(string name, DateTime modifiedDate,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>A file written in memory, stored when it is closed.</summary>
    private sealed class MetadataFileStream(Action<byte[]> closed) : MemoryStream
    {
        private bool _isClosed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_isClosed)
            {
                _isClosed = true;
                closed(ToArray());
            }

            base.Dispose(disposing);
        }
    }
}
