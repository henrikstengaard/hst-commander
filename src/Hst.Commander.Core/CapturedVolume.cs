using Hst.Commander.Abstractions;

namespace Hst.Commander.Core;

/// <summary>
///     Stands for a volume in a captured location (see <see cref="NavigationContext.CaptureLocation" />): only its name
///     and current directory, without a connection or an open file. It can't be read.
/// </summary>
internal sealed class CapturedVolume(string name, IReadOnlyList<string> pathComponents) : IVolume
{
    public string Name => name;

    public IReadOnlyList<string> CurrentPathComponents => pathComponents;

    public IAsyncEnumerable<IEntry> ListEntries(CancellationToken cancellationToken = default) => throw Unsupported();

    public Task ChangeDirectory(IEnumerable<string> components, CancellationToken cancellationToken = default) =>
        throw Unsupported();

    public Task<Stream> OpenRead(string entryName, CancellationToken cancellationToken = default) =>
        throw Unsupported();

    public Task<Stream> OpenWrite(string entryName, CancellationToken cancellationToken = default) =>
        throw Unsupported();

    public Task CreateContainer(string entryName, CancellationToken cancellationToken = default) =>
        throw Unsupported();

    public Task Delete(string entryName, CancellationToken cancellationToken = default) => throw Unsupported();

    public Task Rename(string entryName, string newName, CancellationToken cancellationToken = default) =>
        throw Unsupported();

    public Task SetModifiedDate(string entryName, DateTime modifiedDate,
        CancellationToken cancellationToken = default) => throw Unsupported();

    private static InvalidOperationException Unsupported() => new("A captured location must be opened to use it");
}
