using System.Diagnostics;
using Hst.Commander.Abstractions;
using Hst.Commander.Core.Volumes;

namespace Hst.Commander.Core;

/// <summary>
///     Reports the progress of an <see cref="IContentVolumeCreator" /> as <see cref="CopyProgress" /> with its speed and
///     estimated time left, so it's shown like copying.
/// </summary>
internal sealed class VolumeCreationProgress(IProgress<CopyProgress> progress) : IProgress<VolumeCreatorProgress>
{
    private readonly long _started = Stopwatch.GetTimestamp();

    public void Report(VolumeCreatorProgress value)
    {
        var seconds = Stopwatch.GetElapsedTime(_started).TotalSeconds;
        var bytesPerSecond = seconds > 0 ? value.CompletedBytes / seconds : 0;
        TimeSpan? eta = bytesPerSecond > 0
            ? TimeSpan.FromSeconds(Math.Ceiling(Math.Max(0, value.TotalBytes - value.CompletedBytes) / bytesPerSecond))
            : null;
        progress.Report(new CopyProgress(value.CurrentName, value.CurrentBytes, value.CurrentSize,
            value.CompletedBytes, value.TotalBytes, value.CompletedItems, value.TotalItems, bytesPerSecond, eta));
    }
}
