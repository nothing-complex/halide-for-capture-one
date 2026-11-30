using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

internal sealed partial class SpatialPreview
{
    private const int CompanionLongEdge = 1600;
    private const int MinimumCompanionLongEdge = 640;
    private readonly Dictionary<Guid, ComparisonAttempt> comparisonAttempts = new();
    private CancellationTokenSource? comparisonStop;
    private Task? comparisonWork;

    private sealed record ComparisonAttempt(Guid ImageId, NativeImageRevision Revision, string? Look, int LongEdge);

    private void CancelComparisonPreview() => comparisonStop?.Cancel();

    private void TryStartComparisonPreview(int primaryLongEdge)
    {
        if (disposed || !enabled || queued || !frameCurrent || dragging || CompareSource || OutputRenderActive
            || renderSession.Pending is not null || renderSession.PendingDraft is not null
            || comparisonWork is { IsCompleted: false })
            return;

        // Comparison keeps a small full-canvas bitmap. The selected photo still
        // uses the requested Viewer resolution and its resident renderer.
        var requestedEdge = primaryLongEdge == 0 ? CompanionLongEdge : Math.Min(primaryLongEdge, CompanionLongEdge);
        var cacheRemaining = ViewerCacheBudget.SharedByteLimit - ViewerCacheBudget.Shared.RetainedBytes;
        var edge = Math.Min(requestedEdge, (int)Math.Sqrt(cacheRemaining / 8));
        if (edge < Math.Min(requestedEdge, MinimumCompanionLongEdge)) return;
        var targets = viewer.ReadComparisonTargets(missingFramesOnly: true);
        foreach (var variant in comparisonAttempts.Keys)
            if (!targets.Any(target => target.Source.VariantId == variant))
                comparisonAttempts.Remove(variant);
        foreach (var target in targets)
        {
            var id = target.Source.VariantId;
            var attempt = new ComparisonAttempt(target.Source.ImageId, target.Revision, viewer.ComparisonLookRevision(target), edge);
            if (attempt == comparisonAttempts.GetValueOrDefault(id))
                continue;
            try
            {
                var saved = readBatchLook(id);
                attempt = attempt with { Look = viewer.ComparisonLookRevision(target) };
                if (!saved.HasActiveEffects || saved.Look.Strength <= 0 || attempt.Look is not { } look)
                {
                    comparisonAttempts[id] = attempt;
                    continue;
                }
                var (input, output) = OpticalControls.ResolveColor(!saved.Enabled, saved.Optics.Selections, saved.Optics.Switches);
                var encoding = output.Id;
                var arguments = LookRendererOptions.Build(saved.RenderLook, input.Id, encoding, export: false, draft: false,
                    saved.Optics, fastSynthesis.IsChecked == true);
                var snapshot = HostImageSource.CaptureViewedVariant(window, target.Document, target.Variant, target.Source, input.Space);
                // A first settings read can finish loading the native variant.
                if (snapshot.AdjustmentKey != target.Revision)
                    continue;
                var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                comparisonStop = stop;
                comparisonWork = RenderComparisonAsync(target, attempt, snapshot, look, input.Space, encoding,
                    saved.Look.Strength, PreviewPacking(saved.Look.Strength, input.Space, encoding, saved.Optics, opticsOnly: !saved.Enabled), arguments, stop);
                return;
            }
            catch (Exception error)
            {
                comparisonAttempts[id] = attempt with { Look = viewer.ComparisonLookRevision(target) };
                StartupHook.Log("viewer.companion-failed.v1", new { ErrorKind = error.GetBaseException().GetType().Name });
            }
        }
    }

    private async Task RenderComparisonAsync(ViewerPreview.ComparisonTarget target, ComparisonAttempt attempt,
        HostImageSource.Snapshot snapshot, string look, PreviewInputSpace space, string encoding, double strength,
        ViewerPacking packing, string[] arguments, CancellationTokenSource stop)
    {
        var token = stop.Token;
        try
        {
            var source = await Task.Run(() => snapshot.RenderScaledPreview(attempt.LongEdge, token), token);
            token.ThrowIfCancellationRequested();
            if (!viewer.IsCurrentComparisonTarget(target) || viewer.ComparisonLookRevision(target) != look || OutputRenderActive)
                return;
            OpticalViewerFrame result;
            await using (var worker = new OpticalRenderer(nativePreview: true))
                result = await worker.RenderViewerAsync(source.Width, source.Height, source.FloatBytes, arguments,
                    token, packing, strength, background: true);
            var display = await Task.Run(() => result.Receipt.PackedDisplay ? CreateDisplayBitmap(source, result.Pixels)
                : ViewerDisplayBitmap.Convert(source, result.Pixels, strength, space, encoding, token), token);
            token.ThrowIfCancellationRequested();
            if (!enabled || OutputRenderActive || CompareSource) return;
            if (viewer.PublishComparisonFrame(target, look, display))
                StartupHook.Log("viewer.companion-preview.v1", new
                {
                    SourceBitDepth = source.BitDepth, source.Width, source.Height, InputEncoding = space.ToString(), FilmEncoding = encoding,
                });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            comparisonAttempts[target.Source.VariantId] = attempt;
            StartupHook.Log("viewer.companion-failed.v1", new { ErrorKind = error.GetBaseException().GetType().Name });
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            comparisonStop = null;
            stop.Dispose();
        }
    }

    private static ViewerPacking PreviewPacking(double strength, PreviewInputSpace space, string encoding, Settings optics, bool opticsOnly) =>
        strength == 1 && encoding == "srgb" ? ViewerPacking.Srgb
        : !opticsOnly && optics.Numbers.GetValueOrDefault("enlarger-scale", 1) != 1 ? ViewerPacking.Unpacked
        : space == PreviewInputSpace.Srgb && encoding == "srgb" ? ViewerPacking.SrgbStrength : ViewerPacking.ColorStrength;
}
