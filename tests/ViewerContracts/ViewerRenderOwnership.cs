using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static async Task TestViewerRenderOwnership()
    {
        var session = new ViewerRenderSession<FakeViewerWorker>(() => new());
        var full = session.GetRenderer();
        var draft = session.GetRenderer(draft: true);
        using var settled = session.BeginSettled();
        settled.Rendering = true;
        using var regional = session.TryBeginDraft(usesDraftWorker: false)!;
        Check(session.RenderingFinal && !session.WarmingDraft && session.TryBeginDraft() is null,
            "settled and provisional slots have independent visible ownership");
        session.ClearSource(keepDraftRenderer: false);
        Check(regional.IsCancellationRequested && ReferenceEquals(regional, session.PendingDraft)
            && draft.DisposeCalls == 1 && session.DraftRenderer is null && full.DisposeCalls == 0,
            "disabling during a regional draft releases the otherwise idle draft worker");

        using var cancelWait = new CancellationTokenSource();
        var abandoned = session.DrainWorkersAsync(cancelWait.Token);
        cancelWait.Cancel();
        try { await abandoned; throw new InvalidOperationException("the canceled Viewer drain kept waiting"); }
        catch (OperationCanceledException) { }
        Check(settled.IsCancellationRequested && session.Renderer is null && full.DisposeCalls == 1
            && !session.PreviewWorkersExited.IsCompleted,
            "canceling an output wait leaves both retiring worker processes tracked");
        var draining = session.DrainWorkersAsync(CancellationToken.None);
        full.Exit();
        Check(!draining.IsCompleted, "a new output still waits for the separate draft worker to exit");
        draft.Exit();
        Check(await draining && session.PreviewWorkersExited.IsCompletedSuccessfully
            && draft.DisposeCalls == 1 && full.DisposeCalls == 1, "each process is retired once");

        regional.Dispose();
        using var warmup = session.TryBeginDraft(warmup: true)!;
        regional.Dispose();
        Check(ReferenceEquals(warmup, session.PendingDraft) && session.WarmingDraft,
            "releasing a stale request cannot erase its replacement");
        var replacement = session.GetRenderer(draft: true);
        warmup.Cancel();
        Check(replacement.DisposeCalls == 0 && session.TryBeginDraft() is null,
            "cancellation keeps the draft slot until the original caller retires");
        warmup.Dispose();
        replacement.Exit();
        await session.PreviewWorkersExited;
        Check(replacement.DisposeCalls == 1 && session.PendingDraft is null,
            "a canceled warmup frees its own renderer and slot on disposal");
    }

    private static void TestViewerSourceOwnership()
    {
        var budget = new ViewerCacheBudget(4096);
        var session = new ViewerRenderSession<FakeViewerWorker>(() => new(), budget);
        var id = Guid.NewGuid();
        var revision = new NativeImageRevision(4, 5, 6);
        const string profile = "fixture-profile";
        var identity = new FrameSourceDescription(id, "DNG", PreviewInputSpace.Srgb, profile, revision, "test", "test");
        var description = new FrameDescription(identity, 2, 2, NativeSourceFormat.Rgb16);
        var source = new HostImageSource.Frame(2, 2, new byte[2 * 2 * 16], 16, description);
        var firstCrop = new PreviewCropIdentity(new("pixels", new PreviewCropModel.Rectangle(0, 0, 2, 2)),
            profile, id, "fixture.dng", 128, default, default);
        session.AcceptSource(source, firstCrop, "1200");
        Check(session.HasSource(id, revision, PreviewInputSpace.Srgb, "1200", profile)
            && !session.HasSource(id, revision, PreviewInputSpace.Srgb, "1200", "changed")
            && !session.HasSource(id, revision, PreviewInputSpace.Srgb, "2048", profile),
            "reusable source matches exact profile, shape, revision and Viewer tier");

        var bitmap = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
        bitmap.Freeze();
        var args = new[] { "--film-exposure", "1" };
        session.UseFilmOptions(args);
        session.RememberSourceDisplay(bitmap);
        session.RememberRenderedDisplay(bitmap, 1);
        session.RememberRenderedPixels(source.FloatBytes);
        session.RememberDraftResult((args, new byte[16], true));
        session.DraftPyramid.Remember(source, 1, PreviewInputSpace.Srgb, new HostImageSource.Frame(1, 1, new byte[16], 16));
        var retained = budget.RetainedBytes;
        Check(retained == 128 && session.RenderedDisplay == bitmap, "the session owns all optional preview reservations");

        var changedCrop = firstCrop with { Model = new("pixels", new PreviewCropModel.Rectangle(.25, .25, 1, 1)) };
        var updated = revision with { Geometry = 7 };
        var reads = 0;
        PreviewCropIdentity ReadCrop() { reads++; return changedCrop; }
        Check(session.TryReuseSourceAfterCrop(id, updated with { HighRes = 7 }, PreviewInputSpace.Srgb, "1200", profile, ReadCrop) is null
            && reads == 0, "a native pixel change prevents the crop-only path before reading host geometry");
        Check(session.TryReuseSourceAfterCrop(id, updated, PreviewInputSpace.Srgb, "1200", profile, ReadCrop) == revision
            && ReferenceEquals(session.Source!.FloatBytes, source.FloatBytes) && session.RenderedDisplay == bitmap
            && budget.RetainedBytes == retained, "crop-only updates keep the exact source buffer and display cache");
        session.UseFilmOptions((string[])args.Clone());
        Check(session.RenderedDisplay == bitmap && budget.RetainedBytes == retained, "identical film options retain the render cache");
        session.UseFilmOptions(["--film-exposure", "2"]);
        Check(session.RenderedDisplay is null && session.RenderedPixels is null && session.SourceDisplay == bitmap
            && session.DraftResult is not null, "optical changes only invalidate the corresponding film result");
        session.AcceptSource(source with { FloatBytes = new byte[64] }, null, "2048");
        Check(session.SourceSize == "2048" && session.SourceDisplay is null && session.RenderedArguments is null
            && session.DraftPyramid.RetainedBytes == 0 && session.DraftResult is null && budget.RetainedBytes == 0,
            "a new development discards all old cache leases before it can be reused");
        session.ClearSource(keepDraftRenderer: false);
        Check(session.Source is null && session.SourceCropIdentity is null && session.SourceSize is null,
            "selection removal clears source identity and retained pixels together");
    }

    private sealed class FakeViewerWorker : IAsyncDisposable
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DisposeCalls { get; private set; }
        internal void Exit() => completion.SetResult();
        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return new ValueTask(completion.Task);
        }
    }
}
