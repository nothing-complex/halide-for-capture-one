using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

// One session belongs to one Viewer dispatcher. A cancellation does not
// vacate the request slot until that caller has retired its result.
internal sealed class ViewerRenderSession<TWorker>(Func<TWorker> createWorker, ViewerCacheBudget? cacheBudget = null)
    where TWorker : class, IAsyncDisposable
{
    private readonly ViewerCacheBudget budget = cacheBudget ?? ViewerCacheBudget.Shared;
    private IDisposable? draftResultLease;
    private IDisposable? renderedPixelsLease;
    private IDisposable? sourceDisplayLease;
    private IDisposable? renderedDisplayLease;
    private BitmapSource? sourceDisplay;
    private BitmapSource? renderedDisplay;

    internal Request? Pending { get; private set; }
    internal Request? PendingDraft { get; private set; }
    internal bool RenderingFinal => Pending?.Rendering == true;
    internal bool WarmingDraft => PendingDraft?.Warmup == true;
    internal TWorker? Renderer { get; private set; }
    internal TWorker? DraftRenderer { get; private set; }
    internal Task PreviewWorkersExited { get; private set; } = Task.CompletedTask;
    internal HostImageSource.Frame? Source { get; private set; }
    internal PreviewCropIdentity? SourceCropIdentity { get; private set; }
    internal string? SourceSize { get; private set; }
    internal BitmapSource? SourceDisplay => sourceDisplay;
    internal BitmapSource? RenderedDisplay => renderedDisplay;
    internal byte[]? RenderedPixels { get; private set; }
    internal string[]? RenderedArguments { get; private set; }
    internal double RenderedStrength { get; private set; }
    internal ViewerDraftPyramid DraftPyramid { get; } = new(budget: cacheBudget);
    internal (string[] Arguments, byte[] Pixels, bool Packed)? DraftResult { get; private set; }
    internal bool DraftWarmupAttempted { get; set; }
    internal int LastDraftRevision { get; set; } = -1;

    internal Request BeginSettled()
    {
        if (Pending is not null) throw new InvalidOperationException("A settled Viewer request is already active.");
        return Pending = new Request(this, default, warmup: false, usesDraftWorker: false);
    }

    internal Request? TryBeginDraft(CancellationToken stop = default, bool warmup = false, bool usesDraftWorker = true) =>
        PendingDraft is null ? PendingDraft = new Request(this, stop, warmup, usesDraftWorker) : null;

    private void Finish(Request request)
    {
        if (ReferenceEquals(Pending, request))
        {
            Pending = null;
            return;
        }
        if (!ReferenceEquals(PendingDraft, request))
            return;
        PendingDraft = null;
        if (request.UsesDraftWorker && request.IsCancellationRequested)
            ReleaseRenderer(draft: true);
    }

    internal TWorker GetRenderer(bool draft = false) =>
        draft ? DraftRenderer ??= createWorker() : Renderer ??= createWorker();

    internal void ReleaseRenderer(bool draft = false)
    {
        var worker = draft ? DraftRenderer : Renderer;
        if (draft) DraftRenderer = null;
        else Renderer = null;
        if (worker is null)
            return;
        var exit = worker.DisposeAsync().AsTask();
        PreviewWorkersExited = PreviewWorkersExited.IsCompletedSuccessfully
            ? exit : Task.WhenAll(PreviewWorkersExited, exit);
        _ = ObserveExitAsync(exit);
    }

    internal async Task<bool> DrainWorkersAsync(CancellationToken stop)
    {
        var waiting = Renderer is not null || DraftRenderer is not null || !PreviewWorkersExited.IsCompletedSuccessfully;
        Pending?.Cancel();
        PendingDraft?.Cancel();
        ReleaseRenderer();
        ReleaseRenderer(draft: true);
        await PreviewWorkersExited.WaitAsync(stop).ConfigureAwait(false);
        return waiting;
    }

    private static async Task ObserveExitAsync(Task exit)
    {
        try { await exit.ConfigureAwait(false); }
        catch (Exception error) { StartupHook.Log("Viewer renderer could not exit: " + error.GetBaseException().Message); }
    }

    internal void ResetDraft(bool keepRenderer = false, bool keepSourceLevels = false)
    {
        PendingDraft?.Cancel();
        // A regional draft borrows the settled worker. It cannot retire the
        // separate idle draft worker when the master switch is turned off.
        if (!keepRenderer && PendingDraft?.UsesDraftWorker != true)
            ReleaseRenderer(draft: true);
        if (!keepSourceLevels)
            DraftPyramid.Clear();
        ClearDraftResult();
        DraftWarmupAttempted = false;
        LastDraftRevision = -1;
    }

    internal void AcceptSource(HostImageSource.Frame frame, PreviewCropIdentity? crop, string size)
    {
        ClearSource(keepDraftRenderer: true);
        Source = frame;
        SourceCropIdentity = crop;
        SourceSize = size;
    }

    internal bool HasSource(Guid variant, NativeImageRevision revision, PreviewInputSpace space, string size, string? profileHash) =>
        Source is { Description: { } description } current && description.Source.VariantId == variant
        && description.Source.AdjustmentKey == revision && description.Source.InputEncoding == space && SourceSize == size
        && string.Equals(description.Source.ProfileSha256, profileHash, StringComparison.Ordinal)
        && description.Describes(current.Width, current.Height, current.BitDepth, current.FloatBytes.Length);

    internal NativeImageRevision? TryReuseSourceAfterCrop(Guid variant, NativeImageRevision revision, PreviewInputSpace space,
        string size, string? profileHash, Func<PreviewCropIdentity?> readCrop)
    {
        if (Source is not { Description: { } description } current || SourceCropIdentity is not { } before)
            return null;
        var previous = description.Source.AdjustmentKey;
        if (revision.Geometry <= previous.Geometry || revision.HighRes != previous.HighRes || revision.LowRes != previous.LowRes
            || !HasSource(variant, previous, space, size, profileHash)
            || readCrop() is not { } after || !after.IsCropChangeFrom(before))
            return null;
        Source = current with { Description = description with { Source = description.Source with { AdjustmentKey = revision } } };
        SourceCropIdentity = after;
        return previous;
    }

    internal void ClearSource(bool keepDraftRenderer)
    {
        ResetDraft(keepRenderer: keepDraftRenderer);
        Source = null;
        SourceCropIdentity = null;
        SourceSize = null;
        ClearDisplay(ref sourceDisplay, ref sourceDisplayLease);
        ClearRender();
        RenderedArguments = null;
    }

    internal void UseFilmOptions(string[] arguments)
    {
        if (RenderedArguments is not null && arguments.SequenceEqual(RenderedArguments))
            return;
        RenderedArguments = arguments;
        ClearRender();
    }

    private void ClearRender()
    {
        RenderedPixels = null;
        renderedPixelsLease?.Dispose();
        renderedPixelsLease = null;
        ClearRenderedDisplay();
    }

    internal void RememberRenderedPixels(byte[] pixels)
    {
        renderedPixelsLease?.Dispose();
        renderedPixelsLease = budget.TryRetain(pixels.LongLength);
        RenderedPixels = renderedPixelsLease is not null ? pixels : null;
    }

    internal void ClearRenderedDisplay() => ClearDisplay(ref renderedDisplay, ref renderedDisplayLease);

    internal void RememberRenderedDisplay(BitmapSource display, double strength)
    {
        RememberDisplay(display, ref renderedDisplay, ref renderedDisplayLease);
        RenderedStrength = strength;
    }

    internal void RememberSourceDisplay(BitmapSource display) =>
        RememberDisplay(display, ref sourceDisplay, ref sourceDisplayLease);

    private static void ClearDisplay(ref BitmapSource? cache, ref IDisposable? lease)
    {
        cache = null;
        lease?.Dispose();
        lease = null;
    }

    private void RememberDisplay(BitmapSource bitmap, ref BitmapSource? cache, ref IDisposable? lease)
    {
        ClearDisplay(ref cache, ref lease);
        var stride = ((long)bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 7) / 8;
        lease = budget.TryRetain(stride * bitmap.PixelHeight);
        if (lease is not null)
            cache = bitmap;
    }

    internal void ClearDraftResult()
    {
        DraftResult = null;
        draftResultLease?.Dispose();
        draftResultLease = null;
    }

    internal void RememberDraftResult((string[] Arguments, byte[] Pixels, bool Packed) result)
    {
        ClearDraftResult();
        draftResultLease = budget.TryRetain(result.Pixels.LongLength);
        if (draftResultLease is not null)
            DraftResult = result;
    }

    internal sealed class Request : IDisposable
    {
        private readonly CancellationTokenSource source;
        private ViewerRenderSession<TWorker>? owner;

        internal Request(ViewerRenderSession<TWorker> owner, CancellationToken stop, bool warmup, bool usesDraftWorker)
        {
            this.owner = owner;
            source = stop.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(stop) : new CancellationTokenSource();
            Token = source.Token;
            Warmup = warmup;
            UsesDraftWorker = usesDraftWorker;
        }

        internal CancellationToken Token { get; }
        internal bool IsCancellationRequested => Token.IsCancellationRequested;
        internal bool UsesDraftWorker { get; }
        internal bool Warmup { get; }
        internal bool Rendering { get; set; }
        internal void Cancel() { if (owner is not null) source.Cancel(); }

        public void Dispose()
        {
            var session = owner;
            if (session is null) return;
            owner = null;
            source.Dispose();
            session.Finish(this);
        }
    }
}
