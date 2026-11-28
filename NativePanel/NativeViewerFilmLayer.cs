using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using P1.C1.Tools.Viewer.WPFViewing;
using PaintEventArgs = P1.C1.Tools.Viewer.WPFViewing.WPFControlWithGDIOnPaint.PaintEventArgsWithWPFContext;

// Capture One's image is the first native layer. Place the film immediately
// above it so the host still paints its own crop handles, guides and overlays.
internal sealed class NativeViewerFilmLayer(VariantViewWpf view, Action<PaintEventArgs> paint) : VariantViewWpf.Layer(view)
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string NativeImageLayer = "P1.C1.Tools.Viewer.Layers.PreviewAndImageLayer";
    private static readonly MethodInfo? AddLayer = typeof(ImageViewBaseWpf).GetMethod("AddLayer", Instance, null,
        [typeof(VariantViewWpf.Layer), typeof(int), typeof(int)], null);
    private static readonly MethodInfo? RemoveLayer = typeof(ImageViewBaseWpf).GetMethod("RemoveAndDisposeLayer", Instance, null,
        [typeof(VariantViewWpf.Layer)], null);
    private static readonly MethodInfo? Layers = typeof(VariantViewWpf).GetMethod("GetLayersForWPFOnPaint", Instance, null, Type.EmptyTypes, null);
    private Action<PaintEventArgs>? draw = paint;

    protected override bool IsActive => false;
    protected override void OnPaint(PaintEventArgsWithImageAndPreview args) => draw?.Invoke(args);

    internal static NativeViewerFilmLayer? Attach(VariantViewWpf view, Action<PaintEventArgs> paint)
    {
        if (AddLayer is null || RemoveLayer is null || Layers?.Invoke(view, null) is not IEnumerable<VariantViewWpf.Layer> original
            || original.FirstOrDefault()?.GetType().FullName != NativeImageLayer)
            return null;
        var layer = new NativeViewerFilmLayer(view, paint);
        try
        {
            AddLayer.Invoke(view, [layer, int.MaxValue - 1, int.MaxValue]);
            if (Layers.Invoke(view, null) is IEnumerable<VariantViewWpf.Layer> ordered
                && ordered.Take(2).ToArray() is [var image, var film]
                && image.GetType().FullName == NativeImageLayer && ReferenceEquals(film, layer))
                return layer;
        }
        catch
        {
            layer.Detach();
            throw;
        }
        layer.Detach();
        return null;
    }

    internal void Detach()
    {
        draw = null;
        RemoveLayer!.Invoke(View, [this]);
        Dispose();
    }
}
