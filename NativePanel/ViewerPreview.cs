using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Configuration;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using P1.C1;
using P1.C1.Core;
using P1.C1.Core.Interfaces;
using P1.C1.Core.ModelEntities;
using P1.C1.Tools.Viewer;
using P1.C1.Tools.Viewer.WPFViewing;
using P1.C1.ViewModels.Viewer;
using P1.C1.ViewModels.Windows.ExternalViewer;
using PaintEventArgs = P1.C1.Tools.Viewer.WPFViewing.WPFControlWithGDIOnPaint.PaintEventArgsWithWPFContext;
using SourceRectangle = System.Drawing.Rectangle;

internal sealed class ViewerPreview : IDisposable
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string InactiveDocument = "Activate the selected catalog to resume the Spektrafilm preview.";
    private const string WaitingForGeometry = "Waiting for a visible image in the Viewer.";
    private const string ShowViewer = "Show the Viewer to see the live preview.";
    private const string UniqueViewRequired = "Waiting for the selected image to reach a unique view in the Viewer.";
    private const string RecipeProofing = "Capture One is proofing the source image. Turn off Recipe Proofing to resume Spektrafilm.";
    private const string NamedProofing = "Capture One is showing a named proof profile. Choose Selected Recipe in View → Proof Profile to resume Spektrafilm.";
    private const string BeforeAfterUnavailable = "Switch to the Split View Slider or exit Before/After to see the live preview.";
    private static readonly FieldInfo? ComparisonView = typeof(CompareCapableVariantGridItem).GetField("CompareView", Instance);
    private static readonly PropertyInfo? ComparisonMode = typeof(CompareCapableVariantGridItem).GetProperty("CompareMode", Instance);
    private static readonly FieldInfo? GridModelField = typeof(VariantGridViewWpf).GetField("m_viewModel", Instance);
    private static readonly PropertyInfo? ExternalViewerManager = typeof(VariantViewWpf).Assembly.GetType("P1.C1.Program")
        ?.GetProperty("ExternalViewerWindowManager", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ExternalViewerWindow = typeof(VariantViewWpf).Assembly
        .GetType("P1.C1.Components.Windows.ExternalViewer.ViewerWindowManager")?.GetField("m_viewerWindow", Instance);
    private static readonly PropertyInfo? ColorProfileManager = typeof(VariantViewWpf).Assembly.GetType("P1.C1.Program")
        ?.GetProperty("ColorProfileManager", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? SelectedProofProfile = ColorProfileManager?.PropertyType.GetProperty("RealProofProfile", Instance);
    private const string ProofProfileSetting = nameof(ApplicationSettings.ProofProfileFileName143);
    private readonly object window;
    private readonly Func<Guid, string?> readPreviewLookRevision;
    private readonly Dictionary<Guid, ComparisonFrame> comparisonFrames = new();
    private readonly Dictionary<(FrameworkElement Grid, Guid Variant), Attachment> comparisonSurfaces = new();
    private FrameworkElement? comparisonMirrorGrid;
    private readonly ApplicationSettings applicationSettings;
    private bool selectedNamedProof;
    private readonly byte[] sampleBytes = new byte[4];
    private Attachment? attachment;
    private Attachment? mirroredAttachment;
    private IDisposable? mirroredSurfaceLease;
    private string? lastMirrorError;
    private (BitmapSource Bitmap, ViewerFrameTiming Timing)? firstPaint;
    private (BitmapSource Bitmap, SourceRectangle Bounds, int Width, int Height)? region;
    private IDisposable? regionLease;
    private DispatcherOperation? statusNotification;
    private DispatcherOperation? layoutNotification;
    private BitmapSource? clippingSource;
    private BitmapSource? clippingMask;
    private bool inspectionEnabled;
    private bool disposed;

    internal ViewerPreview(object window, Func<Guid, string?> readPreviewLookRevision)
    {
        this.window = window;
        this.readPreviewLookRevision = readPreviewLookRevision;
        applicationSettings = ApplicationSettings.Default;
        selectedNamedProof = HasSavedNamedProof();
        applicationSettings.PropertyChanged += OnNativeProofSelectionChanged;
    }
    internal string? UnavailableReason { get; private set; }
    internal bool IsPausedForProofing => UnavailableReason is RecipeProofing or NamedProofing;
    internal bool HasPainted => UnavailableReason is null && attachment is { HasDrawn: true } current
        && ReferenceEquals(current.PaintedBitmap, current.Bitmap) && Availability(current) is null;
    internal event Action? StatusChanged;
    internal event Action? LayoutChanged;
    internal event Action<ViewerPixel?>? PixelChanged;

    internal (nint Handle, string? CaptureOneProfile) ReadDisplaySurface()
    {
        if (attachment is not { } current || !current.Painter.IsVisible || !current.OwnsView()
            || PresentationSource.FromVisual(current.Painter) is not HwndSource { IsDisposed: false } source)
            return default;
        return (source.Handle, current.View.MonitorInfo?.ColorProfilePath);
    }

    internal double? ProjectedLongEdge(Guid variant) => UnavailableReason is null && attachment is { HasDrawn: true, PaintUnavailable: null } current
        && current.VariantId == variant ? current.ProjectedLongEdge : null;

    internal bool TryGetDragRegion(Guid variant, int width, int height, int dragEdge, out SourceRectangle bounds)
    {
        bounds = default;
        return attachment is { } current && current.VariantId == variant && Availability(current) is null
            && current.Item.BeforeAfterLabelsViewModel is { HasBeforeView: false }
            && TryReadGeometry(current, width, height, out var geometry)
            && geometry.TryGetDragRegion(width, height, dragEdge, out bounds);
    }

    internal bool ShowRegion(Guid variant, BitmapSource bitmap, SourceRectangle bounds, int width, int height, ViewerFrameTiming? timing)
    {
        if (attachment is not { } current || current.VariantId != variant || Availability(current) is not null
            || current.Item.BeforeAfterLabelsViewModel is not { HasBeforeView: false }
            || bitmap.PixelWidth != bounds.Width || bitmap.PixelHeight != bounds.Height
            || !TryReadGeometry(current, width, height, out var geometry) || !geometry.CanPaintRegion(width, height, bounds))
            return false;
        var lease = ViewerCacheBudget.Shared.TryRetain((long)bounds.Width * bounds.Height * 4);
        if (lease is null)
            return false;
        regionLease?.Dispose();
        regionLease = lease;
        region = (bitmap, bounds, width, height);
        if (timing is { } first)
            TrackFirstPaint(bitmap, first);
        Invalidate(current.View);
        return true;
    }

    internal void ClearRegion()
    {
        if (region is not { } previous)
            return;
        region = null;
        regionLease?.Dispose();
        regionLease = null;
        if (ReferenceEquals(firstPaint?.Bitmap, previous.Bitmap))
            DiscardUnpaintedFrame();
        if (attachment is { } current)
            Invalidate(current.View);
    }

    internal double? MeasureBeforePaint(Guid variant)
    {
        if (disposed) return null;
        try
        {
            if (ProofingReason(ApplicationSettings.Default) is not null) return null;
            var manager = HostDocumentAccess.Current();
            if (manager?.ActiveDocument() is not { } document || !ApprovedCatalog.IsApproved(manager.ActivePath(), document.Path)
                || !IsSelected(document, variant) || ReadGrid(document, variant, out _) is not { IsVisible: true } grid
                || FindVisibleItems(grid, document, variant) is not [{ Item: var item, View: var view }]
                || !CanPaintAfterView(item, view)
                || !view.IsEnabled || view.IsMovie || view.BlackWhiteMode
                || view.WpfViewer is not { InSlideShowMode: false }
                || view.ViewerModel is not { IsDrawable: true, ViewMode: ViewMode.Default or ViewMode.Canvas } model)
                return null;

            // The physical projection depends on the canvas corners. A unit
            // bitmap measures it before a developed frame has been allocated.
            return ViewerGeometry.TryCreate(model.GetClipRectangle(), model.CanvasCoordinates, 1, 1, out var geometry)
                ? geometry.ProjectedLongEdge : null;
        }
        catch (Exception error)
        {
            StartupHook.Log("Spektrafilm initial Viewer geometry: " + ErrorMessage(error));
            return null;
        }
    }

    private FrameworkElement? ReadGrid(ICaptureOneDocument document, Guid variant, out FrameworkElement? mirror)
    {
        var main = Get(window, "Viewer") is { } view ? Get(view, "VariantGridView") as FrameworkElement : null;
        mirror = null;
        // Keep the separate Viewer as the sizing and regional preview target.
        // The main Viewer can show the same bitmap on its own native geometry.
        if (ExternalViewerManager?.GetValue(null) is IViewerWindowManager { IsWindowOpened: true } manager
            && ExternalViewerWindow?.DeclaringType?.IsInstanceOfType(manager) == true
            && ExternalViewerWindow.GetValue(manager) is Window { IsVisible: true, WindowState: not WindowState.Minimized } external
            && ReadExternalGrid(external, document) is { } grid)
        {
            if (main is { IsVisible: true } && !ReferenceEquals(main, grid))
            {
                if (!(attachment is { } current && Owns(current, grid, document, variant))
                    && FindVisibleItems(grid, document, variant).Count != 1
                    && FindVisibleItems(main, document, variant).Count == 1)
                {
                    mirror = grid;
                    return main;
                }
                mirror = main;
            }
            return grid;
        }
        return main;
    }

    private static VariantGridViewWpf? ReadExternalGrid(Window window, ICaptureOneDocument document)
    {
        VariantGridViewWpf? match = null;
        return Visit(window) ? match : null;

        bool Visit(DependencyObject element)
        {
            if (element is UIElement { IsVisible: false })
                return true;
            if (element is VariantGridViewWpf grid)
            {
                if (!grid.IsLoaded || !ReferenceEquals(grid.Document, document))
                    return true;
                if (match is not null)
                    return false;
                match = grid;
                return true;
            }
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
                if (!Visit(VisualTreeHelper.GetChild(element, index)))
                    return false;
            return true;
        }
    }

    internal void TrackFirstPaint(BitmapSource bitmap, ViewerFrameTiming timing)
    {
        if (!ReferenceEquals(attachment?.PaintedBitmap, bitmap))
        {
            if (firstPaint is { } pending && ReferenceEquals(pending.Bitmap, bitmap))
                return;
            DiscardUnpaintedFrame();
            firstPaint = (bitmap, timing);
        }
    }

    internal bool Show(Guid variantId, BitmapSource bitmap, bool refreshPresentation = false, bool showSource = false)
    {
        if (disposed)
            return false;
        if (firstPaint is { } pending && !ReferenceEquals(pending.Bitmap, bitmap)
            && !ReferenceEquals(pending.Bitmap, region?.Bitmap))
            DiscardUnpaintedFrame();

        try
        {
            if (showSource) ClearComparisonFrames();
            var manager = HostDocumentAccess.Current();
            if (manager?.ActiveDocument() is not { } document || !IsSelected(document, variantId))
                return Unavailable("The selected image changed.");
            if (ReadGrid(document, variantId, out var mirror) is not { IsVisible: true } grid)
                return Unavailable(ShowViewer);
            if (GridModelField?.GetValue(grid) is not { } gridModel)
                return Unavailable("Capture One did not expose its Viewer image list.");

            if (attachment is { } current && Owns(current, grid, document, variantId))
            {
                var reason = Availability(current) ?? current.PaintUnavailable;
                var changed = UnavailableReason != reason;
                SetStatus(reason);
                if (changed || refreshPresentation || !ReferenceEquals(current.Bitmap, bitmap))
                {
                    if (!ReferenceEquals(current.Bitmap, bitmap))
                        ClearRegion();
                    current.Bitmap = bitmap;
                    Invalidate(current.View);
                }
                RefreshMirror(mirror, document, variantId, bitmap, refreshPresentation || changed);
                RefreshComparisonSurfaces(current);
                return UnavailableReason is null;
            }

            if (FindVisibleItems(grid, document, variantId) is not [{ Item: var item, View: var view }])
            {
                if (UnavailableReason != UniqueViewRequired)
                    StartupHook.Log($"Selected Viewer image control unavailable under {DescribeVisuals(grid)}");
                return Unavailable(UniqueViewRequired);
            }
            Detach();
            if (Attach(grid, gridModel, document, variantId, item, view, bitmap) is not { } attached)
                return Unavailable("Capture One did not expose a safe paint layer for the live film image.");
            attachment = attached;
            var unavailable = Availability(attached) ?? attached.PaintUnavailable;
            SetStatus(unavailable);
            Invalidate(view);
            RefreshMirror(mirror, document, variantId, bitmap, refreshPresentation);
            RefreshComparisonSurfaces(attached);
            return unavailable is null;
        }
        catch (Exception error)
        {
            const string reason = "Capture One’s Viewer could not show the live preview.";
            if (UnavailableReason != reason)
                StartupHook.Log(ErrorMessage(error));
            return Unavailable(reason);
        }
    }

    internal void RememberComparisonFrame(Guid variant, BitmapSource bitmap, NativeImageRevision revision)
    {
        if (attachment is not { } current || current.VariantId != variant || !ReferenceEquals(current.Bitmap, bitmap)
            || current.ReadViewedVariants().Count is < 2 or > 4 || current.Item.BeforeAfterLabelsViewModel is { HasBeforeView: true }
            || Availability(current) is not null || !bitmap.IsFrozen || bitmap.Format != PixelFormats.Bgra32
            || current.View.Variant is not ICoreVariant native || native.CoreImage is not { IsFileAvailable: true } image
            || HostImageSource.ReadRevision(native) != revision || readPreviewLookRevision(variant) is not { } look)
            return;
        if (comparisonFrames.TryGetValue(variant, out var cached) && ReferenceEquals(cached.Bitmap, bitmap)
            && cached.Matches(current.Document, native, look))
            return;
        RememberComparisonFrame(variant, new(current.Document, image.UUID, revision, look), bitmap);
    }

    internal ComparisonTarget[] ReadComparisonTargets(bool missingFramesOnly = false)
    {
        if (attachment is not { } primary || !HasPainted || primary.Item.BeforeAfterLabelsViewModel is { HasBeforeView: true })
            return [];
        return ReadComparisonTargets(primary, missingFramesOnly);
    }

    private ComparisonTarget[] ReadComparisonTargets(Attachment primary, bool missingFramesOnly)
    {
        var targets = new List<ComparisonTarget>();
        AddTargets(primary.Grid, primary.GridModel, primary.ReadViewedVariants());
        if (comparisonMirrorGrid is { IsVisible: true } mirror && GridModelField?.GetValue(mirror) is { } model)
        {
            if (mirroredAttachment is { } attached && ReferenceEquals(attached.Grid, mirror) && ReferenceEquals(attached.GridModel, model)
                && ReferenceEquals(attached.ReadGridDocument(), primary.Document))
                AddTargets(mirror, model, attached.ReadViewedVariants());
            else if (ReferenceEquals(Get(model, "Document"), primary.Document)
                && Get(model, "ViewedVariants") is IReadOnlyList<GridViewItemData> viewed)
                AddTargets(mirror, model, viewed);
        }
        return targets.ToArray();

        void AddTargets(FrameworkElement grid, object gridModel, IReadOnlyList<GridViewItemData> viewed)
        {
            if (viewed.Count is < 2 or > 4) return;
            foreach (var item in viewed)
            {
                if (!ReferenceEquals(item.Document, primary.Document) || item.Variant is not ICoreVariant native
                    || native.UUID == primary.VariantId || native.CoreImage is not { IsFileAvailable: true, IsICProcessable: true, IsMovie: false, IsCorrupt: false }
                    || missingFramesOnly && (targets.Exists(other => other.Source.VariantId == native.UUID)
                        || comparisonFrames.TryGetValue(native.UUID, out var cached)
                            && cached.Matches(primary.Document, native, readPreviewLookRevision(native.UUID))))
                    continue;
                var (surface, view) = comparisonSurfaces.TryGetValue((grid, native.UUID), out var current)
                    && Owns(current, grid, primary.Document, native.UUID) ? (current.Item, current.View)
                    : FindVisibleItems(grid, primary.Document, native.UUID) is [{ Item: var itemView, View: var variantView }]
                        ? (itemView, variantView) : default;
                if (surface is null || view is null || surface.BeforeAfterLabelsViewModel is { HasBeforeView: true }
                    || view.WpfViewer is not { } painter
                    || !view.IsEnabled || view.IsMovie || view.BlackWhiteMode || painter.InSlideShowMode
                    || (int)view.ShowLocalAdjustmentsMask != 0 || applicationSettings.ExposureWarning && painter.MayShowWarnings)
                    continue;
                var matchingViews = 0;
                foreach (var candidate in viewed)
                    if (ReferenceEquals(candidate.Document, primary.Document) && candidate.Variant?.UUID == native.UUID)
                        matchingViews++;
                if (matchingViews == 1)
                    targets.Add(new(primary.Document, native, grid, gridModel, surface, view, painter,
                        HostProfile.TargetFor(native), HostImageSource.ReadRevision(native)));
            }
        }
    }

    internal string? ComparisonLookRevision(ComparisonTarget target) => readPreviewLookRevision(target.Source.VariantId);

    internal bool IsCurrentComparisonTarget(ComparisonTarget target) =>
        Array.Exists(ReadComparisonTargets(), candidate => candidate == target);

    internal bool PublishComparisonFrame(ComparisonTarget target, string look, BitmapSource bitmap)
    {
        if (!bitmap.IsFrozen || bitmap.Format != PixelFormats.Bgra32 || !IsCurrentComparisonTarget(target)
            || !StringComparer.Ordinal.Equals(ComparisonLookRevision(target), look) || attachment is not { } primary)
            return false;
        if (!RememberComparisonFrame(target.Source.VariantId, new(target.Document, target.Source.ImageId, target.Revision, look), bitmap))
            return false;
        RefreshComparisonSurfaces(primary);
        return true;
    }

    private bool RememberComparisonFrame(Guid variant, ComparisonIdentity identity, BitmapSource bitmap)
    {
        ForgetComparisonFrame(variant);
        // Share one packed bitmap. Each native painter accounts for its own surface.
        if (ViewerCacheBudget.Shared.TryRetain((long)bitmap.PixelWidth * bitmap.PixelHeight * 4) is not { } lease)
            return false;
        comparisonFrames.Add(variant, new(identity, bitmap, lease));
        return true;
    }

    private void RefreshComparisonSurfaces(Attachment primary)
    {
        if (comparisonFrames.Count == 0) return;
        if (primary.Item.BeforeAfterLabelsViewModel is { HasBeforeView: true })
        {
            ClearComparisonFrames();
            return;
        }
        var targets = ReadComparisonTargets(primary, missingFramesOnly: false);
        var active = new HashSet<(FrameworkElement Grid, Guid Variant)>();
        var retained = new HashSet<Guid>();
        if (primary.ReadViewedVariants().Count is >= 2 and <= 4 || targets.Length > 0)
            retained.Add(primary.VariantId);
        foreach (var target in targets)
        {
            var variant = target.Source.VariantId;
            if (!comparisonFrames.TryGetValue(variant, out var frame)) continue;
            retained.Add(variant);
            if (!frame.Matches(primary.Document, target.Variant, readPreviewLookRevision(variant)))
            {
                ForgetComparisonFrame(variant);
                continue;
            }
            var key = (target.Grid, variant);
            active.Add(key);
            if (comparisonSurfaces.TryGetValue(key, out var current)
                && ReferenceEquals(current.Painter, target.Painter) && Owns(current, target.Grid, primary.Document, variant))
                continue;
            DetachComparisonSurface(key);
            var lease = ViewerCacheBudget.Shared.TryRetain((long)frame.Bitmap.PixelWidth * frame.Bitmap.PixelHeight * 4);
            if (lease is null) continue;
            try
            {
                if (Attach(target.Grid, target.GridModel, primary.Document, variant, target.Item, target.View, frame.Bitmap, frame) is { } attached)
                {
                    attached.ComparisonSurfaceLease = lease;
                    comparisonSurfaces.Add(key, attached);
                    lease = null;
                    Invalidate(target.View);
                }
            }
            finally { lease?.Dispose(); }
        }
        foreach (var key in comparisonSurfaces.Keys)
            if (!active.Contains(key)) DetachComparisonSurface(key);
        foreach (var variant in comparisonFrames.Keys)
            if (!retained.Contains(variant)) ForgetComparisonFrame(variant);
    }

    private void DetachComparisonSurface((FrameworkElement Grid, Guid Variant) key)
    {
        if (comparisonSurfaces.Remove(key, out var current)) ReleaseAttachment(current);
    }

    private void ForgetComparisonFrame(Guid variant)
    {
        foreach (var key in comparisonSurfaces.Keys)
            if (key.Variant == variant) DetachComparisonSurface(key);
        if (comparisonFrames.Remove(variant, out var previous)) previous.Lease.Dispose();
    }

    private void ClearComparisonFrames()
    {
        foreach (var variant in comparisonFrames.Keys) ForgetComparisonFrame(variant);
    }

    private bool IsAttached(Attachment current) => ReferenceEquals(attachment, current)
        || ReferenceEquals(mirroredAttachment, current)
        || comparisonSurfaces.TryGetValue((current.Grid, current.VariantId), out var compared) && ReferenceEquals(compared, current);

    private static bool Owns(Attachment current, FrameworkElement grid, ICaptureOneDocument document, Guid variant) =>
        ReferenceEquals(current.Grid, grid) && ReferenceEquals(current.Document, document) && current.VariantId == variant
        && current.View.Variant?.UUID == variant && current.OwnsView()
        && (current.View.IsVisible || current.Item.BeforeAfterLabelsViewModel is { HasBeforeView: true });

    private Attachment? Attach(FrameworkElement grid, object gridModel, ICaptureOneDocument document, Guid variant,
        CompareCapableVariantGridItem item, VariantViewWpf view, BitmapSource bitmap, ComparisonFrame? comparison = null)
    {
        if (view.WpfViewer is not { } painter) return null;
        var readGridDocument = BindGetter<ICaptureOneDocument?>(gridModel, "Document");
        var readViewedVariants = BindGetter<IReadOnlyList<GridViewItemData>>(gridModel, "ViewedVariants");
        var attached = new Attachment(this, variant, document, grid, gridModel, item, view, readGridDocument, readViewedVariants, painter)
        {
            Bitmap = bitmap,
            PaintUnavailable = WaitingForGeometry,
            Comparison = comparison,
        };
        attached.Layer = NativeViewerFilmLayer.Attach(view, attached.OnPaint);
        if (attached.Layer is null) return null;
        try
        {
            if (comparison is null)
            {
                painter.AddHandler(UIElement.MouseMoveEvent, new MouseEventHandler(OnPointerMoved), handledEventsToo: true);
                painter.MouseLeave += OnPointerLeft;
            }
            view.Unloaded += attached.OnUnloaded;
            attached.WatchLayout();
            return attached;
        }
        catch
        {
            ReleaseAttachment(attached);
            throw;
        }
    }

    private void RefreshMirror(FrameworkElement? grid, ICaptureOneDocument document, Guid variant, BitmapSource bitmap, bool refresh)
    {
        comparisonMirrorGrid = grid;
        if (grid is not { IsVisible: true })
        {
            DetachMirror();
            return;
        }
        try
        {
            if (mirroredAttachment is { } current && Owns(current, grid, document, variant)
                && current.Bitmap.PixelWidth == bitmap.PixelWidth && current.Bitmap.PixelHeight == bitmap.PixelHeight)
            {
                if (refresh || !ReferenceEquals(current.Bitmap, bitmap))
                {
                    current.Bitmap = bitmap;
                    Invalidate(current.View);
                }
                return;
            }
            DetachMirror();
            if (GridModelField?.GetValue(grid) is not { } gridModel
                || FindVisibleItems(grid, document, variant) is not [{ Item: var item, View: var view }])
                return;
            // The source and bitmap are shared. Budget one extra packed
            // surface for WPF to present them in a different native window.
            mirroredSurfaceLease = ViewerCacheBudget.Shared.TryRetain((long)bitmap.PixelWidth * bitmap.PixelHeight * 4);
            if (mirroredSurfaceLease is null) return;
            mirroredAttachment = Attach(grid, gridModel, document, variant, item, view, bitmap);
            if (mirroredAttachment is null)
                DetachMirror();
            else
            {
                Invalidate(view);
                lastMirrorError = null;
            }
        }
        catch (Exception error)
        {
            DetachMirror();
            var reason = ErrorMessage(error);
            if (lastMirrorError != reason)
                StartupHook.Log("Could not attach the second Spektrafilm Viewer surface: " + reason);
            lastMirrorError = reason;
        }
    }

    internal bool PauseForProofing()
    {
        if (ProofingReason(ApplicationSettings.Default) is not { } reason)
            return false;
        ClearRegion();
        DiscardUnpaintedFrame();
        if (UnavailableReason != reason)
        {
            SetStatus(reason);
            if (attachment is { } current) Invalidate(current.View);
            if (mirroredAttachment is { } mirror) Invalidate(mirror.View);
        }
        ClearComparisonFrames();
        return true;
    }

    private string? ProofingReason(ApplicationSettings settings)
    {
        if (settings.IsProofingRecipeSettings) return RecipeProofing;
        if (!selectedNamedProof || settings.ProofProfileDisabled || string.IsNullOrWhiteSpace(settings.ProofProfileFileName143))
            return null;

        return ColorProfileManager?.GetValue(null) is { } manager && SelectedProofProfile?.GetValue(manager) is not null
            ? NamedProofing : null;
    }

    private static bool HasSavedNamedProof()
    {
        try
        {
            // The application defaults also name a profile. Only the user's
            // saved value or a live selection counts as opting into this proof.
            var configuration = ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.PerUserRoamingAndLocal);
            return configuration.GetSection("userSettings/P1.C1.ApplicationSettings") is ClientSettingsSection section
                && section.Settings.Get(ProofProfileSetting) is { } entry
                && StringComparer.OrdinalIgnoreCase.Equals(entry.ElementInformation.Source, configuration.FilePath);
        }
        catch (ConfigurationErrorsException) { return false; }
    }

    private void OnNativeProofSelectionChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == ProofProfileSetting)
            selectedNamedProof = !string.IsNullOrWhiteSpace(applicationSettings.ProofProfileFileName143);
    }

    internal void Suspend(string reason = InactiveDocument)
    {
        DiscardUnpaintedFrame();
        Detach();
        if (reason is not (ShowViewer or UniqueViewRequired)) ClearComparisonFrames();
        SetStatus(reason);
    }

    internal void Clear(bool keepComparisonFrames = false)
    {
        DiscardUnpaintedFrame();
        Detach();
        if (!keepComparisonFrames) ClearComparisonFrames();
        SetStatus(null);
    }

    internal void InspectPixels(bool enabled)
    {
        inspectionEnabled = enabled;
        if (!enabled) PixelChanged?.Invoke(null);
    }

    internal void EndFullViewComparison(Guid variant)
    {
        if (attachment is not { } current || current.VariantId != variant
            || current.Item.BeforeAfterLabelsViewModel is not { HasBeforeView: true })
            return;
        try
        {
            if (!ReferenceEquals(HostDocumentAccess.Current()?.ActiveDocument(), current.Document)
                || !IsSelected(current.Document, variant))
                return;
            var program = window.GetType().Assembly.GetType("P1.C1.Program");
            var comparison = program?.GetProperty("VariantViewToggleManager", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(null);
            if (comparison is not null && Get(comparison, "IsEnabled") is true
                && Get(comparison, "SelectedMode")?.ToString() == "FullScreen")
                Call(comparison, "ToggleOff");
        }
        catch (Exception error)
        {
            StartupHook.Log("Could not exit Capture One’s Full View comparison after a Spektrafilm edit: " + ErrorMessage(error));
        }
    }

    internal void ShowClipping(BitmapSource? source, BitmapSource? mask)
    {
        if (ReferenceEquals(clippingSource, source) && ReferenceEquals(clippingMask, mask))
            return;
        clippingSource = source;
        clippingMask = mask;
        if (attachment is { } current)
            Invalidate(current.View);
        if (mirroredAttachment is { } mirror)
            Invalidate(mirror.View);
    }

    private void Detach()
    {
        var previous = attachment;
        attachment = null;
        region = null;
        regionLease?.Dispose();
        regionLease = null;
        DetachMirror();
        comparisonMirrorGrid = null;
        foreach (var key in comparisonSurfaces.Keys) DetachComparisonSurface(key);
        ReleaseAttachment(previous);
    }

    private void DetachMirror()
    {
        var previous = mirroredAttachment;
        mirroredAttachment = null;
        mirroredSurfaceLease?.Dispose();
        mirroredSurfaceLease = null;
        ReleaseAttachment(previous);
    }

    private void ReleaseAttachment(Attachment? previous)
    {
        if (previous is null)
            return;

        previous.View.Unloaded -= previous.OnUnloaded;
        previous.UnwatchLayout();
        previous.ComparisonSurfaceLease?.Dispose();
        if (previous.Comparison is null)
        {
            previous.Painter.RemoveHandler(UIElement.MouseMoveEvent, new MouseEventHandler(OnPointerMoved));
            previous.Painter.MouseLeave -= OnPointerLeft;
            if (inspectionEnabled) PixelChanged?.Invoke(null);
        }
        try
        {
            previous.Layer?.Detach();
            Invalidate(previous.View);
        }
        catch (Exception error)
        {
            StartupHook.Log(ErrorMessage(error));
        }
    }

    private void DiscardUnpaintedFrame()
    {
        if (firstPaint is not { } pending) return;
        firstPaint = null;
        var timing = pending.Timing;
        ViewerFrameTiming.LogUnpublished(timing.Stage, timing.SettingsGeneration, timing.Started, "Unpainted");
    }

    private void OnViewUnloaded(Attachment current)
    {
        if (!IsAttached(current)) return;
        if (ReferenceEquals(attachment, current))
            Suspend(ShowViewer);
        else if (ReferenceEquals(mirroredAttachment, current))
            DetachMirror();
        else DetachComparisonSurface((current.Grid, current.VariantId));
        QueueLayoutUpdate(current.View.Dispatcher);
    }

    private void QueueLayoutUpdate(Attachment current)
    {
        var dispatcher = current.View.Dispatcher;
        if (!dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted)
                _ = dispatcher.InvokeAsync(() => QueueLayoutUpdate(current), DispatcherPriority.Loaded);
            return;
        }
        if (IsAttached(current)) QueueLayoutUpdate(dispatcher);
    }

    private void QueueLayoutUpdate(Dispatcher dispatcher)
    {
        if (disposed || LayoutChanged is null || layoutNotification is not null || dispatcher.HasShutdownStarted)
            return;
        layoutNotification = dispatcher.InvokeAsync(() =>
        {
            layoutNotification = null;
            LayoutChanged?.Invoke();
        }, DispatcherPriority.Loaded);
    }

    public void Dispose()
    {
        disposed = true;
        applicationSettings.PropertyChanged -= OnNativeProofSelectionChanged;
        DiscardUnpaintedFrame();
        Detach();
        ClearComparisonFrames();
        statusNotification?.Abort();
        statusNotification = null;
        layoutNotification?.Abort();
        layoutNotification = null;
        StatusChanged = null;
        LayoutChanged = null;
        PixelChanged = null;
        clippingSource = clippingMask = null;
    }

    private void OnPointerMoved(object sender, MouseEventArgs args)
    {
        if (!inspectionEnabled) return;
        var current = ReferenceEquals(sender, attachment?.Painter) ? attachment : mirroredAttachment;
        if (current is not null && ReferenceEquals(sender, current.Painter))
            PixelChanged?.Invoke(ReadPixelAt(current, args.GetPosition(current.Painter)));
    }

    private void OnPointerLeft(object sender, MouseEventArgs args)
    {
        if (inspectionEnabled && (ReferenceEquals(sender, attachment?.Painter) || ReferenceEquals(sender, mirroredAttachment?.Painter)))
            PixelChanged?.Invoke(null);
    }

    internal ViewerPixel? ReadPixel(Point position) =>
        UnavailableReason is null && attachment is { } current ? ReadPixelAt(current, position) : null;

    private ViewerPixel? ReadPixelAt(Attachment current, Point position)
    {
        if (current.PaintUnavailable is not null || current.Geometry is not { } geometry
            || !ReferenceEquals(current.PaintedBitmap, current.Bitmap)
            || current.PaintedRegion is not null
            || current.Bitmap.Format != PixelFormats.Bgra32 || Availability(current) is not null)
            return null;
        var dpi = VisualTreeHelper.GetDpi(current.Painter);
        if (current.Item.BeforeAfterLabelsViewModel is { HasBeforeView: true }
            && current.View.Clip?.FillContains(current.Painter.TranslatePoint(position, current.View)) != true)
            return null;
        var physical = new Point(position.X * dpi.DpiScaleX, position.Y * dpi.DpiScaleY);
        var image = current.Bitmap;
        if (!geometry.TryMapPixel(physical, image.PixelWidth, image.PixelHeight, out var pixel))
            return null;
        image.CopyPixels(new Int32Rect(pixel.X, pixel.Y, 1, 1), sampleBytes, 4, 0);
        return sampleBytes[3] == 0 ? null : new ViewerPixel(image, pixel.X, pixel.Y, sampleBytes[2], sampleBytes[1], sampleBytes[0]);
    }

    private void Paint(Attachment current, PaintEventArgs args)
    {
        var primary = ReferenceEquals(attachment, current);
        if (!IsAttached(current))
            return;

        try
        {
            if (Availability(current) is { } reason)
            {
                if (primary) SetStatus(reason);
                return;
            }

            var drawing = args.WPFDC;
            var width = current.Bitmap.PixelWidth;
            var height = current.Bitmap.PixelHeight;
            // The native painter scales physical pixels into DIPs. Validate the
            // full-image corners TL, TR, BR, BL and use its pan/zoom/crop clip.
            if (drawing is null || !TryReadGeometry(current, width, height, out var geometry))
            {
                current.PaintUnavailable = WaitingForGeometry;
                if (primary) SetStatus(current.PaintUnavailable);
                return;
            }

            if (current.Clip is not { } cachedClip || cachedClip.Rect != geometry.Clip)
            {
                cachedClip = new RectangleGeometry(geometry.Clip);
                cachedClip.Freeze();
                current.Clip = cachedClip;
            }
            if (current.Transform is not { } transform || transform.Matrix != geometry.Transform)
            {
                transform = new MatrixTransform(geometry.Transform);
                transform.Freeze();
                current.Transform = transform;
            }

            drawing.PushClip(cachedClip);
            BitmapSource? paintedRegion = null;
            try
            {
                if (primary && current.Item.BeforeAfterLabelsViewModel is { HasBeforeView: false } && region is { } patch
                    && TryReadGeometry(current, patch.Width, patch.Height, out var regionGeometry)
                    && regionGeometry.CanPaintRegion(patch.Width, patch.Height, patch.Bounds))
                {
                    var bounds = patch.Bounds;
                    DrawImage(drawing, new MatrixTransform(regionGeometry.Transform), current.ForMonitor(patch.Bitmap),
                        new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
                    paintedRegion = patch.Bitmap;
                }
                else
                {
                    DrawImage(drawing, transform, current.ForMonitor(current.Bitmap), new Rect(0, 0, width, height),
                        ReferenceEquals(current.Bitmap, clippingSource) ? clippingMask : null);
                }
            }
            finally
            {
                drawing.Pop();
            }

            if (!current.HasDrawn)
            {
                current.HasDrawn = true;
                StartupHook.Log($"Viewer preview painted on {current.Painter.GetType().FullName} at {width}x{height}.");
            }
            current.PaintUnavailable = null;
            current.ProjectedLongEdge = geometry.ProjectedLongEdge;
            current.Geometry = geometry;
            current.PaintedBitmap = current.Bitmap;
            current.PaintedRegion = paintedRegion;
            var painted = paintedRegion ?? current.Bitmap;
            if (primary && firstPaint is { } pending && ReferenceEquals(pending.Bitmap, painted))
            {
                firstPaint = null;
                pending.Timing.Log(painted.PixelWidth, painted.PixelHeight);
            }
            if (primary) SetStatus(null);
        }
        catch (Exception error)
        {
            const string reason = "Capture One’s Viewer could not draw the live preview.";
            if (current.PaintUnavailable != reason)
                StartupHook.Log(ErrorMessage(error));
            current.PaintUnavailable = reason;
            if (primary) SetStatus(current.PaintUnavailable);
        }
    }

    private static bool TryReadGeometry(Attachment attachment, int width, int height, out ViewerGeometry geometry)
    {
        var model = attachment.View.ViewerModel;
        return ViewerGeometry.TryCreate(model.GetClipRectangle(), model.CanvasCoordinates, width, height, out geometry);
    }

    private static void DrawImage(DrawingContext drawing, MatrixTransform transform, BitmapSource bitmap, Rect destination,
        BitmapSource? mask = null)
    {
        drawing.PushTransform(transform);
        try
        {
            drawing.DrawImage(bitmap, destination);
            if (mask is not null)
                drawing.DrawImage(mask, destination);
        }
        finally { drawing.Pop(); }
    }

    private static bool IsSelected(ICaptureOneDocument document, Guid variantId) =>
        document is ISelectedCollectionsProvider { PrimarySelectedCollection: ISimpleCollection selection }
        && selection.PrimaryVariant is ICoreVariant variant && variant.UUID == variantId;

    private string? Availability(Attachment current)
    {
        var manager = HostDocumentAccess.Current();
        if (manager is null || !ReferenceEquals(current.Document, manager.ActiveDocument())
            || !ApprovedCatalog.IsApproved(manager.ActivePath(), current.Document.Path))
            return InactiveDocument;
        if (current.Comparison is null && !IsSelected(current.Document, current.VariantId))
            return "The selected image changed.";
        var settings = ApplicationSettings.Default;
        if (ProofingReason(settings) is { } proof)
            return proof;
        var view = current.View;
        if (settings.FocusMaskEnabled)
            return "Capture One’s focus mask is showing the source image. Turn it off to see the film preview.";
        if (settings.ExposureWarning && current.Painter.MayShowWarnings)
            return "Capture One’s exposure warning is showing the source image. Turn it off to see the film preview.";
        if ((int)view.ShowLocalAdjustmentsMask != 0)
            return "Capture One’s layer mask is showing the source image. Hide the mask to see the film preview.";
        if (!CanPaintAfterView(current.Item, view))
            return BeforeAfterUnavailable;
        if (!current.Grid.IsVisible || !view.IsVisible)
            return ShowViewer;
        if (!current.OwnsView())
            return "Waiting for Capture One to finish updating the Viewer layout.";
        if (!view.IsEnabled)
            return "The Viewer is temporarily unavailable.";
        if (view.IsMovie)
            return "Select a still image to use the live preview.";
        if (current.Painter.InSlideShowMode)
            return "Exit the slideshow to resume live preview.";
        if (view.BlackWhiteMode)
            return "Exit the Viewer’s black-and-white mode to resume live preview.";
        if (view.Variant?.UUID != current.VariantId || !ReferenceEquals(view.Document, current.Document)
            || !ReferenceEquals(current.ReadGridDocument(), current.Document))
            return "Waiting for the selected image to reach the Viewer.";
        var viewedVariants = current.ReadViewedVariants();
        current.WatchViewedVariants(viewedVariants);
        if (current.Comparison is { } comparison
            && (viewedVariants.Count is < 2 or > 4 || current.Item.BeforeAfterLabelsViewModel is { HasBeforeView: true }
                || view.Variant is not ICoreVariant native || !comparison.Matches(current.Document, native, readPreviewLookRevision(current.VariantId))))
            return UniqueViewRequired;
        var matchingViews = 0;
        for (var index = 0; index < viewedVariants.Count; index++)
        {
            var item = viewedVariants[index];
            if (item.Variant?.UUID == current.VariantId && ReferenceEquals(item.Document, current.Document))
                matchingViews++;
        }
        if (matchingViews != 1)
            return UniqueViewRequired;
        if (view.ViewerModel is not { IsDrawable: true } model)
            return "Waiting for the selected image to become drawable.";
        return model.ViewMode is ViewMode.Default or ViewMode.Canvas
            ? null : "Exit the Viewer’s current viewing mode to resume live preview.";
    }

    private static bool CanPaintAfterView(CompareCapableVariantGridItem item, VariantViewWpf view)
    {
        if (item.BeforeAfterLabelsViewModel is { HasBeforeView: false })
            return true;
        // The native split clips the two sibling viewers in WPF. Attach to
        // the selected After viewer only after both independent clips exist.
        if (item.BeforeAfterLabelsViewModel is not { HasBeforeView: true }
            || ComparisonMode?.GetValue(item)?.ToString() != "Split"
            || ComparisonView?.GetValue(item) is not VariantViewWpf { IsVisible: true, Clip: RectangleGeometry beforeClip } before
            || view.Clip is not RectangleGeometry afterClip || ReferenceEquals(before.WpfViewer, view.WpfViewer)
            || !ReferenceEquals(before.Document, view.Document)
            || view.Variant?.CoreImage is not { } image || before.Variant?.CoreImage?.UUID != image.UUID
            || !item.IsAncestorOf(view) || !item.IsAncestorOf(before))
            return false;
        var left = before.TransformToAncestor(item).TransformBounds(beforeClip.Bounds);
        var right = view.TransformToAncestor(item).TransformBounds(afterClip.Bounds);
        return !left.IsEmpty && !right.IsEmpty && left.Width > 0 && right.Width > 0
            && left.Height > 0 && right.Height > 0 && left.Right <= right.Left + 1e-6;
    }

    private static List<(CompareCapableVariantGridItem Item, VariantViewWpf View)> FindVisibleItems(
        DependencyObject grid, ICaptureOneDocument document, Guid variant)
    {
        var matches = new List<(CompareCapableVariantGridItem, VariantViewWpf)>(1);
        Visit(grid);
        return matches;

        void Visit(DependencyObject element)
        {
            if (matches.Count > 1 || element is UIElement { IsVisible: false })
                return;
            if (element is CompareCapableVariantGridItem item)
            {
                if (Field(item, "Viewer") is VariantViewWpf { IsLoaded: true, IsVisible: true } view
                    && item.IsAncestorOf(view) && view.Variant?.UUID == variant && ReferenceEquals(view.Document, document))
                    matches.Add((item, view));
                return;
            }
            var count = VisualTreeHelper.GetChildrenCount(element);
            for (var index = 0; index < count; index++)
                Visit(VisualTreeHelper.GetChild(element, index));
        }
    }

    private static string DescribeVisuals(DependencyObject root)
    {
        var names = new StringBuilder();
        var elements = new Queue<DependencyObject>();
        elements.Enqueue(root);
        while (elements.Count > 0 && names.Length < 300)
        {
            var element = elements.Dequeue();
            names.Append(element.GetType().Name).Append(' ');
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
                elements.Enqueue(VisualTreeHelper.GetChild(element, i));
        }
        return names.ToString().TrimEnd();
    }

    private bool Unavailable(string reason)
    {
        Suspend(reason);
        return false;
    }

    private void SetStatus(string? reason)
    {
        if (UnavailableReason == reason || disposed)
            return;
        UnavailableReason = reason;
        if (reason is not null)
            StartupHook.Log($"Viewer preview unavailable: {reason}");
        if (StatusChanged is not null && statusNotification is null)
        {
            var dispatcher = attachment?.View.Dispatcher ?? Dispatcher.FromThread(Thread.CurrentThread);
            if (dispatcher is null || dispatcher.HasShutdownStarted)
                return;
            statusNotification = dispatcher.InvokeAsync(() =>
            {
                statusNotification = null;
                StatusChanged?.Invoke();
            }, DispatcherPriority.Background);
        }
    }

    private static string ErrorMessage(Exception error) =>
        (error is TargetInvocationException { InnerException: { } inner } ? inner : error).Message;

    private static void Invalidate(FrameworkElement view) => Call(view, "InvalidateImage");

    private static object? Get(object instance, string name) =>
        Find(instance.GetType(), name, static (type, key) => type.GetProperty(key, Instance | BindingFlags.DeclaredOnly))
            .GetValue(instance);

    private static Func<T> BindGetter<T>(object instance, string name) =>
        Find(instance.GetType(), name, static (type, key) => type.GetProperty(key, Instance | BindingFlags.DeclaredOnly))
            .GetMethod!.CreateDelegate<Func<T>>(instance);

    private static object? Field(object instance, string name) =>
        Find(instance.GetType(), name, static (type, key) => type.GetField(key, Instance | BindingFlags.DeclaredOnly))
            .GetValue(instance);

    private static object? Call(object instance, string name) =>
        Find(instance.GetType(), name, static (type, key) => type.GetMethod(key, Instance | BindingFlags.DeclaredOnly,
            binder: null, Type.EmptyTypes, modifiers: null)).Invoke(instance, null);

    private static T Find<T>(Type type, string name, Func<Type, string, T?> find) where T : MemberInfo
    {
        for (Type? declaring = type; declaring is not null; declaring = declaring.BaseType)
        {
            var member = find(declaring, name);
            if (member is not null)
                return member;
        }
        throw new MissingMemberException(type.FullName, name);
    }

    internal sealed record ComparisonTarget(ICaptureOneDocument Document, ICoreVariant Variant, FrameworkElement Grid, object GridModel,
        CompareCapableVariantGridItem Item, VariantViewWpf View, WPFViewer Painter, HostProfile.Target Source, NativeImageRevision Revision);

    private sealed record ComparisonIdentity(ICaptureOneDocument Document, Guid ImageId, NativeImageRevision Revision, string Look);

    private sealed record ComparisonFrame(ComparisonIdentity Identity, BitmapSource Bitmap, IDisposable Lease)
    {
        internal bool Matches(ICaptureOneDocument document, ICoreVariant native, string? look) =>
            ReferenceEquals(Identity.Document, document) && StringComparer.Ordinal.Equals(Identity.Look, look)
            && native.CoreImage is { IsFileAvailable: true } image && image.UUID == Identity.ImageId
            && HostImageSource.ReadRevision(native) == Identity.Revision;
    }

    private sealed record Attachment(
        ViewerPreview Owner, Guid VariantId, ICaptureOneDocument Document,
        FrameworkElement Grid, object GridModel, CompareCapableVariantGridItem Item, VariantViewWpf View,
        Func<ICaptureOneDocument?> ReadGridDocument, Func<IReadOnlyList<GridViewItemData>> ReadViewedVariants, WPFViewer Painter)
    {
        private INotifyCollectionChanged? viewedChanges;
        private readonly ViewerMonitorTransform monitor = new();

        internal BitmapSource ForMonitor(BitmapSource srgb) =>
            monitor.Apply(srgb, View.MonitorInfo?.ColorProfilePath);

        internal bool OwnsView() => View.IsLoaded && ReferenceEquals(View.WpfViewer, Painter)
            && Grid.IsAncestorOf(Item) && Item.IsAncestorOf(View) && ReferenceEquals(GridModelField?.GetValue(Grid), GridModel);

        internal void OnPaint(PaintEventArgs args) => Owner.Paint(this, args);
        internal void OnUnloaded(object sender, RoutedEventArgs args) => Owner.OnViewUnloaded(this);

        internal void WatchLayout()
        {
            WatchViewedVariants(ReadViewedVariants());
            if (GridModel is INotifyPropertyChanged changed) changed.PropertyChanged += OnModelChanged;
            Grid.IsVisibleChanged += OnVisibilityChanged;
            View.IsVisibleChanged += OnVisibilityChanged;
        }

        internal void UnwatchLayout()
        {
            if (viewedChanges is not null) viewedChanges.CollectionChanged -= OnViewedVariantsChanged;
            viewedChanges = null;
            if (GridModel is INotifyPropertyChanged changed) changed.PropertyChanged -= OnModelChanged;
            Grid.IsVisibleChanged -= OnVisibilityChanged;
            View.IsVisibleChanged -= OnVisibilityChanged;
        }

        internal void WatchViewedVariants(IReadOnlyList<GridViewItemData> viewed)
        {
            var current = viewed as INotifyCollectionChanged;
            if (ReferenceEquals(current, viewedChanges)) return;
            if (viewedChanges is not null) viewedChanges.CollectionChanged -= OnViewedVariantsChanged;
            viewedChanges = current;
            if (viewedChanges is not null) viewedChanges.CollectionChanged += OnViewedVariantsChanged;
        }

        private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName is "ViewedVariants" or "Document")
                Owner.QueueLayoutUpdate(this);
        }

        private void OnViewedVariantsChanged(object? sender, NotifyCollectionChangedEventArgs args) => Owner.QueueLayoutUpdate(this);
        private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => Owner.QueueLayoutUpdate(this);

        internal NativeViewerFilmLayer? Layer { get; set; }
        internal ComparisonFrame? Comparison { get; init; }
        internal IDisposable? ComparisonSurfaceLease { get; set; }
        internal required BitmapSource Bitmap { get; set; }
        internal string? PaintUnavailable { get; set; }
        internal bool HasDrawn { get; set; }
        internal double ProjectedLongEdge { get; set; }
        internal RectangleGeometry? Clip { get; set; }
        internal MatrixTransform? Transform { get; set; }
        internal ViewerGeometry? Geometry { get; set; }
        internal BitmapSource? PaintedBitmap { get; set; }
        internal BitmapSource? PaintedRegion { get; set; }
    }
}

internal readonly record struct ViewerPixel(BitmapSource Frame, int X, int Y, byte Red, byte Green, byte Blue);

internal enum ViewerFrameStage { Settled, Initial, Drag }

internal readonly record struct ViewerFrameTiming(long Started, long Ready, int SettingsGeneration, string Quality, bool AutoQuality,
    int SourceBitDepth, string SourceFormat, string HostVersion, string HostAssemblySha256, string InputEncoding, string FilmEncoding,
    bool FilmApplied, double? NativeDevelopmentMs, double? FilmRenderAndTransportMs, double? CreateDisplayBitmapMs, OpticalRenderReceipt? Render,
    ViewerFrameStage Stage = ViewerFrameStage.Settled, SourceRectangle? Region = null)
{
    internal static void LogUnpublished(ViewerFrameStage stage, int generation, long started, string outcome) =>
        StartupHook.Log("viewer.unpublished.v1", new
        {
            Stage = stage.ToString(), SettingsGeneration = generation, Outcome = outcome,
            DurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
        });

    internal void Log(int width, int height)
    {
        var painted = Stopwatch.GetTimestamp();
        StartupHook.Log("viewer.performance.v1", new
        {
            FrameId = Guid.NewGuid(), Stage = Stage.ToString(), SettingsGeneration, Quality, AutoQuality, SourceBitDepth, SourceFormat, HostVersion, HostAssemblySha256,
            InputEncoding, FilmEncoding, FilmApplied, Width = width, Height = height, NativeDevelopmentMs, FilmRenderAndTransportMs,
            CreateDisplayBitmapMs, ReadyToPaintMs = Stopwatch.GetElapsedTime(Ready, painted).TotalMilliseconds,
            RequestToPaintMs = Stopwatch.GetElapsedTime(Started, painted).TotalMilliseconds,
            Region = Region is { } region ? new { region.X, region.Y, region.Width, region.Height } : null,
            Worker = Render is { } worker ? new { worker.ProcessId, worker.Request, worker.SourceUploaded,
                worker.PackedDisplay, worker.ParameterContract, worker.AssetContract } : null,
        });
    }
}
