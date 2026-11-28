using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

internal enum LaunchPhase
{
    Starting,
    UnsupportedHost,
    CatalogUnavailable,
    WaitingForCatalog,
    WaitingForPalette,
    LoadingControls,
    Ready,
    Closed,
    Failed,
}

internal enum ViewerHealth { Unchecked, Disabled, WaitingForImage, Rendering, Visible, ProcessingError }

internal sealed record LaunchStatus(LaunchPhase Phase, string Export, ViewerHealth Viewer, string? HostVersion);

internal sealed class LaunchStatusWriter
{
    private readonly object sync = new();
    private readonly Channel<LaunchStatus> updates = Channel.CreateBounded<LaunchStatus>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly Task pump;
    private LaunchStatus? latest;
    private bool completed;

    internal LaunchStatusWriter(Action<LaunchStatus, Action> write, Action<Exception> logFailure) =>
        pump = Task.Run(() => DrainAsync(write, logFailure));

    internal void Report(LaunchStatus status)
    {
        lock (sync)
        {
            if (completed) return;
            Volatile.Write(ref latest, status);
            updates.Writer.TryWrite(status);
        }
    }

    internal Task Complete()
    {
        lock (sync)
        {
            completed = true;
            updates.Writer.TryComplete();
        }
        return pump;
    }

    private async Task DrainAsync(Action<LaunchStatus, Action> write, Action<Exception> logFailure)
    {
        LaunchStatus? published = null;
        var writeErrorLogged = false;
        await foreach (var current in updates.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (current == published || current != Volatile.Read(ref latest)) continue;
            try
            {
                write(current, () =>
                {
                    if (current != Volatile.Read(ref latest)) throw new OperationCanceledException();
                });
                published = current;
                writeErrorLogged = false;
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!writeErrorLogged) logFailure(error);
                writeErrorLogged = true;
            }
        }
    }
}
