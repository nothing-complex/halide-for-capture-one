using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

public static partial class StartupHook
{
    [DllImport("user32.dll", EntryPoint = "GetAncestor", ExactSpelling = true)]
    private static extern nint RootWindow(nint window, uint flags);

    private static async Task TestViewerLayouts(object panel, object spatial, object window)
    {
        if (!File.Exists(Path.Combine(folder, "Capture One user.config.before-proofing")))
            throw new InvalidOperationException("A verified Capture One preferences backup is required for the Viewer layout fixture.");
        var app = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "CaptureOne");
        var selection = new FixtureSelection(panel);
        var candidates = selection.Variants;
        var selected = (Guid)Prop(panel, "DisplayedVariant")!;
        Check(candidates.Length == 4 && candidates[0] == selected, "disposable catalog provides four real still-image targets");

        var settingsType = app.GetType("P1.C1.ApplicationSettings", true)!;
        var settings = settingsType.GetProperty("Default", Flags)!.GetValue(null)!;
        var onlyPrimary = settingsType.GetProperty("ViewerShowOnlyPrimary", Flags)!;
        var wasOnlyPrimary = (bool)onlyPrimary.GetValue(settings)!;
        var comparison = app.GetType("P1.C1.Program", true)!.GetProperty("VariantViewToggleManager", Flags)!.GetValue(null)!;
        var wasComparisonEnabled = (bool)Prop(comparison, "IsEnabled")!;
        var selectedMode = comparison.GetType().GetProperty("SelectedMode", Flags)!;
        var originalMode = selectedMode.GetValue(comparison);
        var splitter = comparison.GetType().GetProperty("SplitterRelativePosition", Flags)!;
        var originalSplitter = splitter.GetValue(comparison);
        var viewer = Field(spatial, "viewer")!;
        var allFilmFrames = new HashSet<BitmapSource>(ReferenceEqualityComparer.Instance);
        var comparedFrames = new Dictionary<Guid, BitmapSource>();
        var toggle = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var originalToggle = toggle.IsChecked;
        FrameworkElement Grid() => (FrameworkElement)Prop(Prop(window, "Viewer")!, "VariantGridView")!;
        IDictionary ComparisonFrames() => (IDictionary)Field(viewer, "comparisonFrames")!;
        IDictionary ComparisonSurfaces() => (IDictionary)Field(viewer, "comparisonSurfaces")!;
        object ComparisonSurface(FrameworkElement grid, Guid variant) => ComparisonSurfaces().Values.Cast<object>()
            .Single(surface => ReferenceEquals(Prop(surface, "Grid"), grid) && Equals(Prop(surface, "VariantId"), variant));
        BitmapSource? ComparisonBitmap(Guid variant) => ComparisonFrames()[variant] is { } frame
            ? (BitmapSource)Prop(frame, "Bitmap")! : null;

        async Task RenderLayout(int count, int primary, params int[] companionSlots)
        {
            var expected = candidates[primary];
            var companions = companionSlots.ToDictionary(slot => candidates[slot], slot => comparedFrames[candidates[slot]]);
            selection.Select(expected, candidates[..count]);
            var started = Stopwatch.GetTimestamp();
            var lastSeen = "initializing";
            do
            {
                var grid = Grid();
                var model = Field(grid, "m_viewModel")!;
                var list = ((IEnumerable)Prop(model, "ViewedVariants")!).Cast<object>().ToArray();
                var inspected = NativeViewerNodes(grid, selection).ToArray();
                lastSeen = $"list {list.Length}, visible {inspected.Length}, requested {expected}, " +
                    $"selected {Prop(panel, "DisplayedVariant")}, state {Prop(viewer, "UnavailableReason")}";
                if (list.Length == count && inspected.Length == count && Field(spatial, "frameCurrent") is true
                    && Field(viewer, "attachment") is { } attachment && Equals(Prop(attachment, "VariantId"), expected)
                    && Prop(viewer, "HasPainted") is true && Field(spatial, "viewerFrame") is BitmapSource bitmap)
                {
                    allFilmFrames.Add(bitmap);
                    foreach (var entry in ComparisonFrames().Values)
                        allFilmFrames.Add((BitmapSource)Prop(entry!, "Bitmap")!);
                    var painter = (Visual)Prop(attachment, "Painter")!;
                    var expectedPaint = inspected.Single(view => view.Id == expected);
                    var layers = inspected.Select(view => (view.Id, Film: ImageLayers(view.Painter)
                        .OfType<BitmapSource>().Where(allFilmFrames.Contains).ToArray())).ToArray();
                    lastSeen += $", painted {string.Join(", ", layers.Where(layer => layer.Film.Length > 0).Select(layer => layer.Id))}";
                    if (ReferenceEquals(expectedPaint.Painter, painter) && layers.Single(layer => layer.Id == expected)
                            .Film is [var film] && ReferenceEquals(film, bitmap) &&
                        layers.Where(layer => layer.Id != expected).All(layer => companions.TryGetValue(layer.Id, out var prior)
                            ? layer.Film is [var companion] && ReferenceEquals(companion, prior) && !ReferenceEquals(companion, bitmap)
                            : layer.Film.Length == 0 || layer.Film is [var automatic]
                                && ReferenceEquals(automatic, ComparisonBitmap(layer.Id)) && !ReferenceEquals(automatic, bitmap)))
                    {
                        comparedFrames[expected] = bitmap;
                        Check(true, $"{count}-image native layout routes the active film frame and {companions.Count} retained frame(s) to their own photos");
                        return;
                    }
                }
                await Task.Delay(100);
            } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(35));
            throw new InvalidOperationException($"Native Viewer did not settle for {count} images and primary slot {primary + 1}: {lastSeen}");
        }

        async Task TestLayoutSignals()
        {
            await Grid().Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var current = Field(viewer, "attachment")!;
            var collection = Field(current, "viewedChanges");
            var layer = Prop(current, "Layer")!;
            var model = Prop(current, "GridModel")!;
            Check(collection is INotifyCollectionChanged && ReferenceEquals(collection, Prop(model, "ViewedVariants")),
                "the active paint surface observes Capture One's live viewed-variant collection");
            var deadline = spatial.GetType().GetField("nextViewerCheck", Flags)!;
            var layoutChanged = viewer.GetType().GetEvent("LayoutChanged", Flags)!;
            var notices = 0;
            Action count = () => notices++;
            layoutChanged.GetAddMethod(nonPublic: true)!.Invoke(viewer, new object[] { count });
            try
            {
                var frame = Field(spatial, "viewerFrame");
                var reset = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset);
                deadline.SetValue(spatial, long.MaxValue);
                Call(current, "OnViewedVariantsChanged", collection, reset);
                var first = Field(viewer, "layoutNotification") as DispatcherOperation;
                Call(current, "OnViewedVariantsChanged", collection, reset);
                Check(first is not null && ReferenceEquals(first, Field(viewer, "layoutNotification")) && notices == 0,
                    "two synchronous grid events schedule one UI refresh");
                await first!.Task;
                Check(notices == 1 && !Equals(deadline.GetValue(spatial), long.MaxValue)
                    && ReferenceEquals(frame, Field(spatial, "viewerFrame")),
                    "the layout notification wakes presentation before its fallback deadline and keeps the cached film");
                var before = notices;
                await RenderLayout(2, 0);
                Check(notices > before, "adding a second real Capture One view reaches the native collection subscription");
                await RenderLayout(2, 1, 0);
                await Grid().Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                before = notices;
                Call(current, "OnViewedVariantsChanged", collection, reset);
                Check(Field(current, "viewedChanges") is null && Field(layer, "draw") is null
                    && Field(viewer, "layoutNotification") is null && notices == before,
                    "a retired native view owns neither the paint callback nor a layout subscription");
            }
            finally
            {
                layoutChanged.GetRemoveMethod(nonPublic: true)!.Invoke(viewer, new object[] { count });
                deadline.SetValue(spatial, 0L);
            }
        }

        async Task TestComparisonRevision()
        {
            var compared = ComparisonSurface(Grid(), candidates[0]);
            var unchanged = ComparisonSurface(Grid(), candidates[1]);
            var layer = Prop(compared, "Layer")!;
            var view = Prop(compared, "View")!;
            var native = Prop(view, "Variant")!;
            var painter = (Visual)Prop(compared, "Painter")!;
            var original = ComparisonBitmap(candidates[0])!;
            var primary = Field(spatial, "viewerFrame");
            Call(Prop(native, "Settings")!, "IncrementHighResCounter");
            var started = Stopwatch.GetTimestamp();
            BitmapSource? replacement;
            do
            {
                replacement = ComparisonBitmap(candidates[0]);
                if (replacement is not null && !ReferenceEquals(replacement, original) && ImageLayers(painter).Contains(replacement))
                    break;
                await Task.Delay(100);
            } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15));
            Check(replacement is not null && !ReferenceEquals(replacement, original) && ImageLayers(painter).Contains(replacement)
                && ReferenceEquals(ComparisonSurface(Grid(), candidates[1]), unchanged) && ReferenceEquals(Field(spatial, "viewerFrame"), primary)
                && Equals(Prop(panel, "DisplayedVariant"), candidates[3]) && Field(layer, "draw") is null
                && !ImageLayers(painter).Contains(original),
                "an inactive photo's native revision replaces its own frame without rerendering or reselecting the primary");
        }

        async Task TestAutomaticComparison()
        {
            var primary = Field(spatial, "viewerFrame");
            var session = Field(spatial, "renderSession")!;
            var source = Prop(session, "Source");
            var worker = Prop(session, "Renderer");
            var started = Stopwatch.GetTimestamp();
            var ids = candidates[2..];
            do
            {
                var views = NativeViewerNodes(Grid(), selection).ToDictionary(view => view.Id, view => view.Painter);
                var frames = ids.Select(ComparisonBitmap).ToArray();
                if (frames.All(frame => frame is not null && frame.IsFrozen && Math.Max(frame.PixelWidth, frame.PixelHeight) <= 1600)
                    && frames.Distinct(ReferenceEqualityComparer.Instance).Count() == ids.Length
                    && ids.Select((id, index) => views.TryGetValue(id, out var pane)
                        && ImageLayers(pane).Contains(frames[index]!)).All(painted => painted))
                {
                    Check(Equals(Prop(panel, "DisplayedVariant"), candidates[1]) && ReferenceEquals(primary, Field(spatial, "viewerFrame"))
                        && ReferenceEquals(source, Prop(session, "Source")) && ReferenceEquals(worker, Prop(session, "Renderer")),
                        "two unvisited RAWs paint their own automatic companion frames while the primary keeps its source and worker");
                    return;
                }
                await Task.Delay(100);
            } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20));
            var cache = viewer.GetType().Assembly.GetType("ViewerCacheBudget", true)!;
            var shared = cache.GetProperty("Shared", Flags)!.GetValue(null)!;
            var sizes = ids.Select(id => ComparisonBitmap(id) is { } frame ? $"{frame.PixelWidth}x{frame.PixelHeight}" : "missing");
            throw new InvalidOperationException("The two unvisited companion RAWs did not paint independently. "
                + $"Companion frames {string.Join(", ", sizes)}, shared bytes {Prop(shared, "RetainedBytes")}.");
        }

        async Task TestSplitComparison()
        {
            var initial = (BitmapSource)Field(spatial, "viewerFrame")!;
            var exposure = Field(panel, "exposure")!;
            var edit = exposure.GetType().GetProperty("Value", Flags)!;
            var oldExposure = (double)edit.GetValue(exposure)!;
            var readings = new List<object>();
            try
            {
                selectedMode.SetValue(comparison, Enum.Parse(selectedMode.PropertyType, "Split"));
                Call(comparison, "ToggleOn");
                var edge = await CheckSplit(.25, selected, unchanged: initial, differentFrom: null, minimumEdge: null);
                edit.SetValue(exposure, oldExposure >= 1 ? oldExposure - .25 : oldExposure + .25);
                await CheckSplit(.75, selected, unchanged: null, differentFrom: initial, minimumEdge: edge);
                var edited = (BitmapSource)Field(spatial, "viewerFrame")!;
                edit.SetValue(exposure, oldExposure);
                selection.Select(candidates[1], candidates[1]);
                if (Prop(comparison, "IsEnabled") is false) Call(comparison, "ToggleOn");
                await CheckSplit(.5, candidates[1], unchanged: null, differentFrom: edited, minimumEdge: null);
            }
            finally
            {
                if (Equals(Prop(panel, "DisplayedVariant"), selected)) edit.SetValue(exposure, oldExposure);
                Call(comparison, "ToggleOff");
                File.WriteAllText(Path.Combine(folder, "viewer-split-comparison.json"), JsonSerializer.Serialize(readings,
                    new JsonSerializerOptions { WriteIndented = true }));
            }

            async Task<double> CheckSplit(double position, Guid expected, BitmapSource? unchanged,
                BitmapSource? differentFrom, double? minimumEdge)
            {
                splitter.SetValue(comparison, Convert.ChangeType(position, splitter.PropertyType));
                var started = Stopwatch.GetTimestamp();
                object? lastReading = null;
                do
                {
                    if (Field(viewer, "attachment") is { } current
                        && Prop(current, "Item") is FrameworkElement item
                        && Prop(Prop(item, "BeforeAfterLabelsViewModel")!, "HasBeforeView") is true
                        && Field(item, "CompareView") is FrameworkElement { IsVisible: true, Clip: RectangleGeometry leftClip } before
                        && Prop(current, "View") is FrameworkElement { IsVisible: true, Clip: RectangleGeometry rightClip } after)
                    {
                        var left = before.TransformToAncestor(item).TransformBounds(leftClip.Bounds);
                        var right = after.TransformToAncestor(item).TransformBounds(rightClip.Bounds);
                        var beforeVariant = Prop(before, "Variant")!;
                        var afterVariant = Prop(after, "Variant")!;
                        var afterId = selection.Identity(afterVariant);
                        var beforeImage = Prop(Prop(beforeVariant, "CoreImage")!, "UUID");
                        var afterImage = Prop(Prop(afterVariant, "CoreImage")!, "UUID");
                        var bitmap = Field(spatial, "viewerFrame") as BitmapSource;
                        if (bitmap is not null) allFilmFrames.Add(bitmap);
                        var filmOnBefore = ImageLayers(before).OfType<BitmapSource>().Any(allFilmFrames.Contains);
                        var afterLayers = ImageLayers(after).OfType<BitmapSource>().Where(allFilmFrames.Contains).ToArray();
                        var filmOnAfter = afterLayers is [var visible] && ReferenceEquals(visible, bitmap);
                        var expectedFrame = unchanged is not null
                            ? ReferenceEquals(bitmap, unchanged) : !ReferenceEquals(bitmap, differentFrom);
                        var hasSplitFrame = left.Width > 24 && right.Width > 24 && Math.Abs(left.Right - right.Left) <= 1
                            && (!minimumEdge.HasValue || right.Left > minimumEdge.Value)
                            && afterId == expected && beforeImage is Guid && Equals(beforeImage, afterImage)
                            && !filmOnBefore && filmOnAfter && expectedFrame
                            && Field(spatial, "frameCurrent") is true && Prop(viewer, "HasPainted") is true;
                        bool? beforeReadout = null;
                        bool? afterReadout = null;
                        if (hasSplitFrame && Prop(current, "Painter") is FrameworkElement painter)
                        {
                            var y = (right.Top + right.Bottom) / 2;
                            object? ReadAt(double x) => Call(viewer, "ReadPixel", item.TranslatePoint(new Point(x, y), painter));
                            beforeReadout = ReadAt(right.Left - 12) is not null;
                            afterReadout = ReadAt(right.Left + 12) is { } pixel && ReferenceEquals(Prop(pixel, "Frame"), bitmap);
                        }
                        var painted = hasSplitFrame && beforeReadout is false && afterReadout is true;
                        lastReading = new
                        {
                            position, expected, expectedFrame, painted, filmOnBefore, filmOnAfter, beforeReadout, afterReadout,
                            mode = Prop(item, "CompareMode")?.ToString(),
                            beforeId = selection.Identity(beforeVariant), afterId, left = Bounds(left), right = Bounds(right),
                            sameDocument = ReferenceEquals(Prop(before, "Document"), Prop(after, "Document")),
                            beforeImage, afterImage,
                            unavailable = Prop(viewer, "UnavailableReason"),
                        };
                        if (painted)
                        {
                            readings.Add(lastReading);
                            Check(true, position switch
                            {
                                .25 => "native split paints and reads the cached film frame only on the selected After side",
                                .75 => "dragging the native split and editing film exposure updates only the live After side",
                                _ => "native split rebinds to a second RAW with no retained film from the first selection",
                            });
                            return right.Left;
                        }
                    }
                    await Task.Delay(100);
                } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20));
                readings.Add(lastReading ?? new { position, unavailable = Prop(viewer, "UnavailableReason") });
                throw new InvalidOperationException($"Native split did not settle for variant {expected} at {position:P0}.");
            }

            static object Bounds(Rect rect) => new { rect.Left, rect.Top, rect.Right, rect.Bottom };
        }

        async Task TestNativeComparison()
        {
            var previous = (BitmapSource)Field(spatial, "viewerFrame")!;
            var selectedAttachment = Field(viewer, "attachment")!;
            var model = LiveViewerModel(Prop(selectedAttachment, "View")!);
            var modelType = model.GetType();
            File.WriteAllLines(Path.Combine(folder, "viewer-model.txt"),
                new[] { modelType.FullName! }.Concat(modelType.GetMembers(Flags)
                    .Where(member => System.Text.RegularExpressions.Regex.IsMatch(member.Name, "scale|zoom|pan|translat", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    .Select(member => member.ToString()!)));
            selectedMode.SetValue(comparison, Enum.Parse(selectedMode.PropertyType, "FullScreen"));
            await EnterFullView();
            Call(comparison, "ToggleOff");
            await RenderLayout(1, 0);
            Check(ReferenceEquals(Field(spatial, "viewerFrame"), previous),
                "ending native Before/After returns to the same cached selected film bitmap");

            var exposure = Field(panel, "exposure")!;
            var edit = exposure.GetType().GetProperty("Value", Flags)!;
            var originalExposure = (double)edit.GetValue(exposure)!;
            await EnterFullView();
            try
            {
                edit.SetValue(exposure, originalExposure >= 1 ? originalExposure - .25 : originalExposure + .25);
                Check(Prop(comparison, "IsEnabled") is false,
                    "a film exposure movement exits native Full View Before/After immediately");
                await RenderLayout(1, 0);
                Check(!ReferenceEquals(Field(spatial, "viewerFrame"), previous),
                    "the same Viewer now paints the newly edited film image in After");
            }
            finally
            {
                Call(comparison, "ToggleOff");
                edit.SetValue(exposure, originalExposure);
            }
            await RenderLayout(1, 0);

            async Task EnterFullView()
            {
                Call(comparison, "ToggleOn");
                var started = Stopwatch.GetTimestamp();
                do
                {
                    var current = Field(viewer, "attachment");
                    if (current is not null && Prop(current, "Item") is { } item
                        && Prop(Prop(item, "BeforeAfterLabelsViewModel")!, "HasBeforeView") is true
                        && (Prop(viewer, "UnavailableReason") as string)?.Contains("Before/After", StringComparison.Ordinal) == true
                        && !ImageLayers(Grid()).OfType<BitmapSource>().Any(allFilmFrames.Contains))
                    {
                        Check(Prop(comparison, "IsEnabled") is true,
                            "native Full View Before/After creates its before view and excludes Spektrafilm from the drawing");
                        return;
                    }
                    await Task.Delay(100);
                } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20));
                throw new InvalidOperationException($"Capture One did not suspend the film overlay in its native comparison mode. State: {Prop(viewer, "UnavailableReason")}");
            }
        }

        async Task TestAutoMemoryRefusal()
        {
            await RenderLayout(1, 0);
            var quality = (ComboBox)Field(spatial, "previewSize")!;
            var priorQuality = quality.SelectedItem;
            var draft = (ComboBox)Field(spatial, "dragPreviewSize")!;
            var priorDraft = draft.SelectedItem;
            var session = Field(spatial, "renderSession")!;
            var viewport = Field(spatial, "viewportQuality")!;
            var status = (TextBlock)Field(spatial, "status")!;
            var retry = (Button)Field(spatial, "retryViewer")!;
            var memoryType = spatial.GetType().Assembly.GetType("RenderMemoryBudget", throwOnError: true)!;
            var memory = memoryType.GetProperty("SystemMemory", Flags)!.GetValue(null)!;
            var available = memoryType.GetFields(Flags).Single(field => field.FieldType == typeof(Func<long?>));
            var priorMemory = available.GetValue(memory);
            var dispatcher = quality.Dispatcher;
            object Quality(string id) => quality.Items.Cast<object>().Single(item => Equals(Prop(item, "Id"), id));
            try
            {
                // Memory drops after the UI sizes the frame. The normal reserve
                // sees the smaller budget on the native and worker threads.
                available.SetValue(memory, (Func<long?>)(() => dispatcher.CheckAccess()
                    ? 16L * 1024 * 1024 * 1024 : 800L * 1024 * 1024));
                draft.SelectedItem = draft.Items.Cast<object>().Single(item => Equals(Prop(item, "LongEdge"), 0));
                Call(session, "ReleaseRenderer", false);
                quality.SelectedItem = Quality("auto");
                Call(viewport, "Update", 4000d, 2d / 3d, null, Environment.TickCount64, true);
                spatial.GetType().GetField("viewportSeedPending", Flags)!.SetValue(spatial, false);
                await WaitFor(() => Field(spatial, "frameCurrent") is true && Prop(viewer, "HasPainted") is true
                    && Prop(viewport, "ReducedForMemory") is true && status.Text.Contains("memory limit", StringComparison.Ordinal),
                    "Auto did not recover from the scoped render budget.");
                var frame = (BitmapSource)Field(spatial, "viewerFrame")!;
                var fallback = File.ReadLines(Path.Combine(folder, "panel.log"))
                    .Where(line => line.Contains("viewer.memory-fallback.v1", StringComparison.Ordinal)).ToArray();
                using var record = JsonDocument.Parse(fallback.Single());
                var details = record.RootElement.GetProperty("Details");
                Check(details.GetProperty("From").GetString() == "4096" && details.GetProperty("To").GetString() == "2560"
                    && Math.Max(frame.PixelWidth, frame.PixelHeight) <= 2560 && Equals(Prop(quality.SelectedItem, "Id"), "auto"),
                    "Auto retries exactly once at a lower tier and paints the look with Auto still selected");

                quality.SelectedItem = Quality("4096");
                await WaitFor(() => retry.Visibility == Visibility.Visible
                    && status.Text.Contains("system memory for this frame", StringComparison.Ordinal),
                    "Manual quality did not report the scoped render budget refusal.");
                Check(Equals(Prop(quality.SelectedItem, "Id"), "4096") && Field(spatial, "frameCurrent") is false
                    && File.ReadLines(Path.Combine(folder, "panel.log"))
                        .Count(line => line.Contains("viewer.memory-fallback.v1", StringComparison.Ordinal)) == 1,
                    "manual 4096 stays selected and reports memory pressure without falling back");
            }
            finally
            {
                available.SetValue(memory, priorMemory);
                Call(session, "ReleaseRenderer", false);
                draft.SelectedItem = priorDraft;
                quality.SelectedItem = priorQuality;
                Call(spatial, "RequestRefresh");
            }

            async Task WaitFor(Func<bool> condition, string message)
            {
                var started = Stopwatch.GetTimestamp();
                while (!condition())
                {
                    if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(20))
                        throw new TimeoutException(message + " " + status.Text);
                    await Task.Delay(50);
                }
            }
        }

        async Task TestExternalViewer()
        {
            var quality = (ComboBox)Field(spatial, "previewSize")!;
            var previous = quality.SelectedItem;
            var program = app.GetType("P1.C1.Program", true)!;
            var manager = program.GetProperty("ExternalViewerWindowManager", Flags)!.GetValue(null)!;
            var open = manager.GetType().GetMethods(Flags).Single(method => method.Name == "ShowViewer"
                && method.GetParameters().Length == 2);
            var hook = panel.GetType().Assembly.GetType("StartupHook", true)!;
            var palette = hook.GetField("owner", Flags)!.GetValue(null)!;
            var previousTab = Prop(palette, "Current")!;
            var filmTab = hook.GetField("tab", Flags)!.GetValue(null)!;
            var otherTab = ((IEnumerable)Prop(palette, "Tabs")!).Cast<object>().First(item => !ReferenceEquals(item, filmTab));
            var selectTab = hook.GetMethod("SelectTab", Flags)!;
            var renderSession = Field(spatial, "renderSession")!;
            var workspaceManager = program.GetProperty("WorkspaceManager", Flags)!.GetValue(null)!;
            var workspace = Prop(workspaceManager, "ActiveWorkspace")!;
            var viewerWindowSettings = Prop(workspace, "ViewerWindowSettings")!;
            bool InFullscreen() => Prop(viewerWindowSettings, "Fullscreen") is true;
            var readings = new List<object>();
            try
            {
                // A fixed Viewer size isolates window handoff from Auto quality.
                quality.SelectedItem = quality.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "1200");
                await RenderLayout(1, 0);
                var main = (BitmapSource)Field(spatial, "viewerFrame")!;
                var mainAttachment = Field(viewer, "attachment")!;
                var oldNativeLayer = Prop(mainAttachment, "Layer")!;
                var mainHandle = ((System.Windows.Forms.Form)window).Handle;
                CheckDisplayReport("main-before", mainAttachment, mainHandle);
                var cacheType = viewer.GetType().Assembly.GetType("ViewerCacheBudget", true)!;
                var cache = cacheType.GetProperty("Shared", Flags)!.GetValue(null)!;
                var limit = (long)cacheType.GetField("SharedByteLimit", Flags)!.GetRawConstantValue()!;
                var nativeSource = Prop(renderSession, "Source");
                var worker = Prop(renderSession, "Renderer");
                Window external;
                (object Attachment, BitmapSource Frame) first;
                using (var pressure = (IDisposable)Call(cache, "TryRetain", limit - (long)Prop(cache, "RetainedBytes")!)!)
                {
                    open.Invoke(manager, new[] { window, Field(panel, "document") });
                    external = (Window)Field(manager, "m_viewerWindow")!;
                    first = await WaitBound(external, candidates[0]);
                    Check(ReferenceEquals(first.Frame, main) && Field(oldNativeLayer, "draw") is null
                        && Field(viewer, "mirroredAttachment") is null,
                        "a full optional surface budget keeps the preferred external Viewer on the same cached frame");
                }
                var firstMirror = await WaitMirrored(candidates[0], first.Frame);
                Check(!ReferenceEquals(Prop(firstMirror, "Painter"), Prop(first.Attachment, "Painter"))
                    && GetClip(firstMirror) != GetClip(first.Attachment) && Field(viewer, "mirroredSurfaceLease") is not null
                    && ReferenceEquals(Prop(renderSession, "Source"), nativeSource) && ReferenceEquals(Prop(renderSession, "Renderer"), worker),
                    "both native windows paint one bitmap using separate geometry under the shared surface budget");
                var mirrorPainter = (Visual)Prop(firstMirror, "Painter")!;
                var mirrorDpi = VisualTreeHelper.GetDpi(mirrorPainter);
                var mirrorClip = GetClip(firstMirror);
                var center = new Point((mirrorClip.Left + mirrorClip.Width / 2) / mirrorDpi.DpiScaleX,
                    (mirrorClip.Top + mirrorClip.Height / 2) / mirrorDpi.DpiScaleY);
                Check(Call(viewer, "ReadPixelAt", firstMirror, center) is { } sample && ReferenceEquals(Prop(sample, "Frame"), first.Frame),
                    "the main Viewer samples the shared bitmap through its own native transform");
                Record("external-open", first);
                var externalHandle = new WindowInteropHelper(external).Handle;
                Check(externalHandle != 0 && externalHandle != mainHandle, "the separate Viewer owns a distinct native window");
                CheckDisplayReport("external", first.Attachment, externalHandle);

                var menu = Prop(external, "ViewerViewMenuCommands")!;
                var fullscreen = Prop(menu, "FullscreenMode")!;
                void ToggleFullscreen()
                {
                    Call(fullscreen, "Update");
                    Call(fullscreen, "Execute");
                }
                if (InFullscreen())
                {
                    ToggleFullscreen();
                    first = await WaitBound(external, candidates[0], _ => !InFullscreen());
                }
                var source = Prop(renderSession, "Source");
                var openClip = GetClip(first.Attachment);
                var initialWidth = external.ActualWidth;
                var initialHeight = external.ActualHeight;
                external.Width = initialWidth > external.MinWidth + 150 ? initialWidth - 120 : initialWidth + 120;
                external.Height = initialHeight > external.MinHeight + 150 ? initialHeight - 120 : initialHeight + 120;
                var resized = await WaitBound(external, candidates[0],
                    attachment => Math.Abs(external.ActualWidth - initialWidth) >= 80 && GetClip(attachment) != openClip);
                Check(ReferenceEquals(resized.Frame, first.Frame) && ReferenceEquals(Prop(renderSession, "Source"), source),
                    "resizing the separate Viewer updates the native film clip without redeveloping the source");
                Record("external-resize", resized);
                var resizeClip = GetClip(resized.Attachment);

                ToggleFullscreen();
                var enlarged = await WaitBound(external, candidates[0],
                    attachment => InFullscreen() && GetClip(attachment) != resizeClip);
                Check(ReferenceEquals(enlarged.Frame, first.Frame) && ReferenceEquals(Prop(renderSession, "Source"), source),
                    "the actual fullscreen command repaints the external film with new geometry and reuses the bitmap and native source");
                Record("external-fullscreen", enlarged);

                selectTab.Invoke(null, [palette, otherTab]);
                var hiddenTool = await WaitBound(external, candidates[0],
                    _ => ReferenceEquals(Prop(palette, "Current"), otherTab));
                Check(ReferenceEquals(hiddenTool.Frame, enlarged.Frame),
                    "switching away from the Spektrafilm tool keeps the fullscreen external preview");
                Record("external-other-tab", hiddenTool);

                selection.Select(candidates[1], candidates[1]);
                var second = await WaitBound(external, candidates[1]);
                Check(!ReferenceEquals(first.Frame, second.Frame) && Field(Prop(first.Attachment, "Layer")!, "draw") is null,
                    "the external Viewer promptly replaces the old film when the selected RAW changes");
                Record("external-selection", second);
                var fullscreenClip = GetClip(second.Attachment);
                ToggleFullscreen();
                var restoredWindow = await WaitBound(external, candidates[1],
                    attachment => !InFullscreen() && GetClip(attachment) != fullscreenClip);
                Check(ReferenceEquals(restoredWindow.Frame, second.Frame) && ReferenceEquals(Prop(palette, "Current"), otherTab),
                    "leaving fullscreen keeps the selected film on the external Viewer with a different tab active");
                Record("external-windowed", restoredWindow);
                var secondMirror = await WaitMirrored(candidates[1], restoredWindow.Frame);
                Check(!ReferenceEquals(firstMirror, secondMirror) && Field(Prop(firstMirror, "Layer")!, "draw") is null,
                    "the main Viewer replaces its old paint callback and shares only the newly selected RAW's bitmap");

                Call(manager, "CloseViewer");
                var restored = await WaitBound(Grid(), candidates[1]);
                Check(ReferenceEquals(restored.Frame, restoredWindow.Frame) && Field(Prop(restoredWindow.Attachment, "Layer")!, "draw") is null,
                    "closing the external Viewer resumes the main Viewer with the same film and detaches the closed callback");
                Check(Field(viewer, "mirroredAttachment") is null && Field(viewer, "mirroredSurfaceLease") is null
                    && Field(Prop(secondMirror, "Layer")!, "draw") is null,
                    "closing the external Viewer retires the second surface's callback and storage allowance");
                Record("external-close", restored);
                CheckDisplayReport("main-after", restored.Attachment, mainHandle);
                await TestComparisonWindows();
                toggle.IsChecked = false;
                Check(Field(viewer, "attachment") is null, "the master switch detaches the live Viewer for the report fallback");
                var fallback = DisplayReport();
                Check(fallback.GetProperty("WindowsDisplaySource").GetString() == "MainWindow"
                    && fallback.GetProperty("CaptureOneViewerIccSha256").ValueKind == JsonValueKind.Null,
                    "the report marks a main-window fallback when the Viewer has no live attachment");
                File.WriteAllText(Path.Combine(folder, "display-presentation-fallback.json"), fallback.GetRawText());
            }
            finally
            {
                if (Prop(manager, "IsWindowOpened") is true) Call(manager, "CloseViewer");
                selectTab.Invoke(null, [palette, previousTab]);
                quality.SelectedItem = previous;
                File.WriteAllText(Path.Combine(folder, "viewer-external-window.json"), JsonSerializer.Serialize(readings,
                    new JsonSerializerOptions { WriteIndented = true }));
            }

            async Task TestComparisonWindows()
            {
                var variant = candidates[1];
                selection.Select(variant, candidates[..2]);
                open.Invoke(manager, new[] { window, Field(panel, "document") });
                var external = (Window)Field(manager, "m_viewerWindow")!;
                var companion = candidates[0];
                var started = Stopwatch.GetTimestamp();
                var mainViews = 0;
                var externalViews = 0;
                object? mainSurface = null;
                object? externalSurface = null;
                BitmapSource? shared = null;
                var painted = false;
                do
                {
                    var mainNodes = NativeViewerNodes(Grid(), selection).ToArray();
                    var externalNodes = NativeViewerNodes(external, selection).ToArray();
                    mainViews = mainNodes.Length;
                    externalViews = externalNodes.Length;
                    if (ComparisonBitmap(companion) is { } bitmap)
                    {
                        mainSurface = ComparisonSurfaces().Values.Cast<object>().SingleOrDefault(surface =>
                            ReferenceEquals(Prop(surface, "Grid"), Grid()) && Equals(Prop(surface, "VariantId"), companion));
                        externalSurface = ComparisonSurfaces().Values.Cast<object>().SingleOrDefault(surface =>
                            Prop(surface, "Grid") is FrameworkElement grid && ReferenceEquals(Window.GetWindow(grid), external)
                            && Equals(Prop(surface, "VariantId"), companion));
                        var mainPaint = mainNodes.Where(item => item.Id == companion).Select(item => item.Painter).ToArray();
                        var externalPaint = externalNodes.Where(item => item.Id == companion).Select(item => item.Painter).ToArray();
                        var externalPrimary = externalNodes.Where(item => item.Id == variant).Select(item => item.Painter).ToArray();
                        if (mainSurface is not null && mainViews == 2 && mainPaint is [var mainPainter]
                            && ReferenceEquals(Prop(mainSurface, "Painter"), mainPainter) && ImageLayers(mainPainter).Contains(bitmap)
                            && externalPrimary is [var primaryPainter] && Field(spatial, "viewerFrame") is BitmapSource primaryFrame
                            && !ReferenceEquals(bitmap, primaryFrame) && ImageLayers(primaryPainter).Contains(primaryFrame)
                            && !ImageLayers(primaryPainter).Contains(bitmap))
                        {
                            painted = externalViews switch
                            {
                                1 => externalSurface is null && externalPaint.Length == 0,
                                2 => externalSurface is not null && externalPaint is [var externalPainter]
                                    && ReferenceEquals(Prop(externalSurface, "Painter"), externalPainter)
                                    && ImageLayers(externalPainter).Contains(bitmap)
                                    && Prop(externalSurface, "ComparisonSurfaceLease") is IDisposable,
                                _ => false,
                            };
                            if (painted)
                            {
                                shared = bitmap;
                                break;
                            }
                        }
                    }
                    await Task.Delay(50);
                } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(12));

                Check(painted && mainSurface is not null && Prop(mainSurface, "ComparisonSurfaceLease") is IDisposable,
                    $"each native grid paints only its visible photos with a lease for each companion surface (main {mainViews}, external {externalViews})");
                var retiredLayer = externalSurface is not null ? Prop(externalSurface, "Layer")! : null;
                Call(manager, "CloseViewer");
                await WaitBound(Grid(), variant, _ => NativeViewerNodes(Grid(), selection)
                    .Any(item => item.Id == companion && ImageLayers(item.Painter).Contains(shared!)));
                Check((retiredLayer is null || Field(retiredLayer, "draw") is null)
                    && ReferenceEquals(ComparisonBitmap(companion), shared) && ComparisonSurfaces().Values.Cast<object>()
                        .All(surface => ReferenceEquals(Prop(surface, "Grid"), Grid())),
                    "closing the separate Viewer leaves the main companion painted from its cached frame");
            }

            void Record(string transition, (object Attachment, BitmapSource Frame) paint)
            {
                readings.Add(new
                {
                    transition,
                    variant = Prop(paint.Attachment, "VariantId"),
                    width = paint.Frame.PixelWidth,
                    height = paint.Frame.PixelHeight,
                    nativeGrid = Prop(paint.Attachment, "Grid")!.GetType().FullName,
                    fullscreen = InFullscreen(),
                    clip = GetClip(paint.Attachment).ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
            }

            JsonElement DisplayReport()
            {
                using var report = JsonDocument.Parse((string)Call(panel, "BuildSupportDetails")!);
                Check(report.RootElement.GetProperty("SchemaVersion").GetInt32() == 7,
                    "support details use the Viewer display source schema");
                return report.RootElement.GetProperty("ViewerPresentation").Clone();
            }

            void CheckDisplayReport(string transition, object attachment, nint expectedRoot)
            {
                var target = Call(viewer, "ReadDisplaySurface")!;
                var hwnd = (nint)Field(target, "Item1")!;
                var profile = Prop(Prop(Prop(attachment, "View")!, "MonitorInfo")!, "ColorProfilePath") as string;
                var report = DisplayReport();
                var hash = report.GetProperty("CaptureOneViewerIccSha256").GetString();
                var installDirectory = Path.Combine(Environment.SystemDirectory, "spool", "drivers", "color");
                var expectedHash = profile is not null && Path.IsPathFullyQualified(profile)
                    && StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(profile), installDirectory)
                    && File.Exists(profile)
                    ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(profile))).ToLowerInvariant() : null;
                Check(hwnd != 0 && RootWindow(hwnd, 2) == expectedRoot && report.GetProperty("WindowsDisplaySource").GetString() == "Viewer"
                    && report.GetProperty("Encoding").GetString() == "sRGB" && hash == expectedHash
                    && (profile is null || !report.GetRawText().Contains(profile, StringComparison.OrdinalIgnoreCase)),
                    $"the {transition} report follows the actual painter window and includes only its installed ICC fingerprint");
                File.WriteAllText(Path.Combine(folder, $"display-presentation-{transition}.json"), report.GetRawText());
            }

            static Rect GetClip(object attachment) => (Rect)Prop(Prop(attachment, "Geometry")!, "Clip")!;

            async Task<object> WaitMirrored(Guid variant, BitmapSource bitmap)
            {
                var started = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15))
                {
                    if (Field(viewer, "mirroredAttachment") is { } current && ReferenceEquals(Prop(current, "Grid"), Grid())
                        && Equals(Prop(current, "VariantId"), variant) && ReferenceEquals(Prop(current, "PaintedBitmap"), bitmap)
                        && ImageLayers((Visual)Prop(current, "Painter")!).OfType<BitmapSource>().Any(layer => ReferenceEquals(layer, bitmap)))
                        return current;
                    await Task.Delay(75);
                }
                throw new TimeoutException($"The main Viewer did not paint the shared film while the separate Viewer was open. "
                    + $"Grid visible {Grid().IsVisible}, attached {Field(viewer, "mirroredAttachment") is not null}.");
            }

            async Task<(object Attachment, BitmapSource Frame)> WaitBound(FrameworkElement surface, Guid variant,
                Func<object, bool>? geometryReady = null)
            {
                var started = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20))
                {
                    if (Field(spatial, "frameCurrent") is true && Prop(viewer, "HasPainted") is true
                        && Field(viewer, "attachment") is { } attached && Prop(attached, "Grid") is FrameworkElement grid
                        && (surface is Window host ? ReferenceEquals(Window.GetWindow(grid), host) : ReferenceEquals(grid, surface))
                        && Equals(Prop(attached, "VariantId"), variant) && Field(spatial, "viewerFrame") is BitmapSource bitmap
                        && Math.Max(bitmap.PixelWidth, bitmap.PixelHeight) == 1200
                        && ImageLayers((Visual)Prop(attached, "Painter")!).OfType<BitmapSource>().Any(image => ReferenceEquals(image, bitmap))
                        && (!ReferenceEquals(grid, Grid()) || Prop(manager, "IsWindowOpened") is false)
                        && (geometryReady is null || geometryReady(attached)))
                        return (attached, bitmap);
                    await Task.Delay(75);
                }
                throw new TimeoutException($"The Viewer did not paint the selected film in the expected grid. "
                    + $"Fullscreen {InFullscreen()}, status {Prop(viewer, "UnavailableReason")}.");
            }
        }

        try
        {
            onlyPrimary.SetValue(settings, false);
            if (wasComparisonEnabled) Call(comparison, "ToggleOff");
            toggle.IsChecked = true;
            await RenderLayout(1, 0);
            await TestLayoutSignals();
            await RenderLayout(4, 1, 0);
            await TestAutomaticComparison();
            await RenderLayout(4, 3, 0, 1);
            await TestComparisonRevision();
            await RenderLayout(1, 0);
            Check(((IDictionary)Field(viewer, "comparisonFrames")!).Count == 0
                && ((IDictionary)Field(viewer, "comparisonSurfaces")!).Count == 0,
                "returning to a single image releases comparison frames and their paint callbacks");
            await TestNativeComparison();
            await TestSplitComparison();
            await TestAutoMemoryRefusal();
            await TestExternalViewer();
        }
        finally
        {
            selectedMode.SetValue(comparison, originalMode);
            splitter.SetValue(comparison, originalSplitter);
            if (Prop(comparison, "IsEnabled") is bool enabled && enabled != wasComparisonEnabled)
                Call(comparison, wasComparisonEnabled ? "ToggleOn" : "ToggleOff");
            selection.Select(candidates[0], candidates[0]);
            toggle.IsChecked = originalToggle;
            onlyPrimary.SetValue(settings, wasOnlyPrimary);
        }
        Check(Equals(Prop(comparison, "IsEnabled"), wasComparisonEnabled), "disposable layout fixture restored the native Before/After setting");
        Check(Equals(selectedMode.GetValue(comparison), originalMode) && Equals(splitter.GetValue(comparison), originalSplitter),
            "disposable layout fixture restored the native comparison mode and split position");
        Check(Equals(onlyPrimary.GetValue(settings), wasOnlyPrimary), "disposable Viewer fixture restores the native primary-only preference");
        File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native Viewer layout assertions");
    }
}
