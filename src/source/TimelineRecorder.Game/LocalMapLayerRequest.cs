#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Brio.Resources;

namespace TimelineRecorder.Game;

// Only the current request is polled by the UI. A worker never publishes to UI state.
internal sealed class LocalMapLayerRequest : IDisposable
{
    private sealed record Pending(uint Territory, LoadedMapLayers.Snapshot? Layout, CancellationTokenSource Cancellation,
        Task<LocalMapLayerCatalog.Snapshot> Work);

    private readonly object gate = new();
    private readonly Func<uint, CancellationToken, Task<LocalMapLayerCatalog.Snapshot>> read;
    private readonly Func<LoadedMapLayers.Snapshot, CancellationToken, Task<LocalMapLayerCatalog.Snapshot>> readLoaded;

    internal LocalMapLayerRequest() : this(static (territory, token) =>
        LocalMapLayerCatalog.ReadAsync(GameDataProvider.Instance, territory, token)) { }

    internal LocalMapLayerRequest(Func<uint, CancellationToken, Task<LocalMapLayerCatalog.Snapshot>> read,
        Func<LoadedMapLayers.Snapshot, CancellationToken, Task<LocalMapLayerCatalog.Snapshot>>? readLoaded = null)
    {
        this.read = read;
        this.readLoaded = readLoaded ?? ((layout, token) => LocalMapLayerCatalog.ReadLoadedAsync(GameDataProvider.Instance, layout, token));
    }
    private Pending? current;
    private bool disposed;

    internal LocalMapLayerCatalog.Snapshot? Poll(uint territory, bool refresh, LoadedMapLayers.Snapshot? layout = null)
    {
        lock (gate)
        {
            if (disposed) return null;
            if (territory == 0)
            {
                RetireCurrent();
                return new(0, "", LocalMapLayerCatalog.Status.NoTerritory, []);
            }
            if (refresh || current?.Territory != territory || !ReferenceEquals(current?.Layout, layout))
            {
                RetireCurrent();
                var cancellation = new CancellationTokenSource();
                var token = cancellation.Token;
                var work = Task.Run(() => layout == null ? read(territory, token) : readLoaded(layout, token), token);
                current = new(territory, layout, cancellation, work);
            }
            var task = current!.Work;
            if (!task.IsCompleted) return null;
            if (task.IsCompletedSuccessfully) return task.Result;
            _ = task.Exception;
            return new(territory, "", LocalMapLayerCatalog.Status.ReadFailed, []);
        }
    }

    internal void Invalidate()
    {
        lock (gate) RetireCurrent();
    }

    private void RetireCurrent()
    {
        if (current is not { } old) return;
        current = null;
        _ = StopAsync(old);
    }

    private static async Task StopAsync(Pending old)
    {
        try { await old.Cancellation.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { }
        try { await old.Work.ConfigureAwait(false); }
        catch (Exception) { } // Retired work has no consumer.
        finally { old.Cancellation.Dispose(); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            RetireCurrent();
        }
    }
}
