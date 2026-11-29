using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private static object LiveViewerModel(object view)
    {
        var type = view.GetType();
        while (type is not null && type.FullName != "P1.C1.Tools.Viewer.WPFViewing.VariantViewWpf")
            type = type.BaseType;
        return type!.GetProperty("ViewerModel", Flags | BindingFlags.DeclaredOnly)!.GetValue(view)!;
    }

    private static async Task TestNativeDraftPyramid(object spatial, object source)
    {
        var picker = (ComboBox)Field(spatial, "dragPreviewSize")!;
        var previous = picker.SelectedItem;
        var loading = spatial.GetType().GetField("loading", Flags)!;
        var options = ((IEnumerable)picker.ItemsSource).Cast<object>().ToArray();
        var cache = Field(spatial, "draftPyramid")!;
        var encoding = Prop(Prop(Prop(source, "Description")!, "Source")!, "InputEncoding")!;

        void Select(object item)
        {
            loading.SetValue(spatial, true);
            try { picker.SelectedItem = item; }
            finally { loading.SetValue(spatial, false); }
            Call(spatial, "RequestRefresh");
        }

        object? Cached(int edge) => Call(cache, "Find", source, edge, encoding);

        async Task<object> Load(int edge)
        {
            Select(options.Single(item => Equals(Prop(item, "LongEdge"), edge)));
            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(20))
            {
                if (Field(spatial, "pendingDraft") is null && Cached(edge) is { } draft)
                    return draft;
                await Task.Delay(50);
            }
            throw new TimeoutException($"The licensed Viewer did not prepare the {edge} px drag source.");
        }

        try
        {
            var small = await Load(720);
            var readLook = (Delegate)Field(spatial, "getSettings")!;
            var encodingChoice = ((ComboBox)Field(spatial, "outputSpace")!).SelectedItem;
            if (readLook.DynamicInvoke() is { } look && Prop(look, "Strength") is 1d && Prop(encodingChoice, "Id") is "srgb")
            {
                var prepainted = Field(spatial, "draftResult");
                var floatBytes = ((byte[])Prop(small, "FloatBytes")!).LongLength;
                Check(prepainted is not null && Field(prepainted, "Item3") is true
                    && Field(prepainted, "Item2") is byte[] packed && packed.LongLength * 4 == floatBytes,
                    "full-strength sRGB drag warmup retains only four display bytes per pixel");
            }
            var large = await Load(1600);
            var back = await Load(720);
            var bytes = ((byte[])Prop(small, "FloatBytes")!).LongLength + ((byte[])Prop(large, "FloatBytes")!).LongLength;
            Check(ReferenceEquals(back, small) && ReferenceEquals(large, Cached(1600))
                && ReferenceEquals(source, Field(spatial, "source")),
                "switching 720 to 1600 and back reuses the two float levels of the same developed RGB16 source");
            Check((long)Prop(cache, "RetainedBytes")! >= bytes && (long)Prop(cache, "RetainedBytes")! <= 128L * 1024 * 1024,
                "the licensed Viewer's cached drag levels stay within the byte limit");
            Select(options.Single(item => Equals(Prop(item, "LongEdge"), 0)));
            Check(Cached(720) is null && Cached(1600) is null && (long)Prop(cache, "RetainedBytes")! == 0,
                "turning off drag preview clears retained levels immediately");
            var reloaded = await Load(720);
            Check(!ReferenceEquals(small, reloaded) && ((byte[])Prop(small, "FloatBytes")!).SequenceEqual(
                (byte[])Prop(reloaded, "FloatBytes")!),
                "rebuilding an evicted drag level produces identical float pixels");
            File.AppendAllText(Path.Combine(folder, "host-smoke.log"),
                $"Draft pyramid reused at least {bytes} bytes across 720 and 1600 px without redeveloping the RAW." + Environment.NewLine);
        }
        finally { Select(previous); }
    }

    private static async Task TestViewerCacheAllowance(object panel, object spatial)
    {
        var quality = (ComboBox)Field(spatial, "previewSize")!;
        var draft = (ComboBox)Field(spatial, "dragPreviewSize")!;
        var strength = Field(panel, "strength")!;
        var strengthValue = strength.GetType().GetProperty("Value", Flags)!;
        var oldQuality = quality.SelectedItem;
        var oldDraft = draft.SelectedItem;
        var oldStrength = strengthValue.GetValue(strength);
        var loading = spatial.GetType().GetField("loading", Flags)!;
        var assembly = spatial.GetType().Assembly;
        var budget = assembly.GetType("ViewerCacheBudget")!.GetProperty("Shared", Flags)!.GetValue(null)!;
        var scheduler = (SemaphoreSlim)assembly.GetType("HostImageSource")!.GetField("SchedulerSlot", Flags)!.GetValue(null)!;
        var viewer = Field(spatial, "viewer")!;
        long Retained() => (long)Prop(budget, "RetainedBytes")!;
        void Pick(ComboBox picker, object value)
        {
            loading.SetValue(spatial, true);
            try { picker.SelectedItem = value; }
            finally { loading.SetValue(spatial, false); }
            Call(spatial, "RequestRefresh");
        }
        void Size(string id) => Pick(quality, quality.Items.Cast<object>().Single(item => Equals(Prop(item, "Id"), id)));
        async Task WaitFor(Func<bool> ready, string message)
        {
            var started = Stopwatch.GetTimestamp();
            while (!ready())
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(20))
                    throw new TimeoutException(message);
                await Task.Delay(35);
            }
        }
        async Task<BitmapSource> Settled(string size)
        {
            await WaitFor(() => Field(spatial, "frameCurrent") is true && Field(spatial, "sourceSize") as string == size
                && Field(spatial, "pending") is null && Prop(viewer, "HasPainted") is true,
                $"The managed cache fixture did not paint the settled {size}px Viewer.");
            return (BitmapSource)Field(spatial, "viewerFrame")!;
        }
        static byte[] PixelHash(BitmapSource bitmap)
        {
            var stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            return SHA256.HashData(pixels);
        }

        try
        {
            Call(spatial, "SetEnabled", false);
            Size("1200");
            Pick(draft, draft.Items.Cast<object>().Single(item => Equals(Prop(item, "LongEdge"), 0)));
            strengthValue.SetValue(strength, 50d);
            Check(Retained() == 0, "clearing the Viewer releases its optional draft levels and render replies");
            var limit = (long)budget.GetType().GetField("SharedByteLimit", Flags)!.GetRawConstantValue()!;
            byte[] withoutCache;
            object? developed;
            using (var hold = (IDisposable)Call(budget, "TryRetain", limit)!)
            {
                Check(hold is not null, "the fixture reserves the optional cache allowance in a separate owner");
                Call(spatial, "SetEnabled", true);
                withoutCache = PixelHash(await Settled("1200"));
                developed = Field(spatial, "source");
                Check(Field(spatial, "renderedPixels") is null && Field(spatial, "renderedDisplay") is null && Retained() == limit
                    && developed is not null && Prop(developed, "BitDepth") is 16,
                    "a saturated shared cache still paints from high-depth source without keeping reusable render or bitmap copies");
            }
            Call(spatial, "RequestRefresh");
            var cachedImage = await Settled("1200");
            var cached = PixelHash(cachedImage);
            var reply = (byte[])Field(spatial, "renderedPixels")!;
            var displayBytes = ((long)cachedImage.PixelWidth * cachedImage.Format.BitsPerPixel + 7) / 8 * cachedImage.PixelHeight;
            Check(reply is not null && Retained() == reply.LongLength + displayBytes,
                $"admitted float and display entries account for their actual bytes ({Retained()} retained, {reply?.LongLength}+{displayBytes} expected)");
            Check(ReferenceEquals(developed, Field(spatial, "source")) && withoutCache.SequenceEqual(cached),
                "cached and uncached film paints match byte for byte from the same RGB16 development");
            var previousSource = Field(spatial, "source");
            strengthValue.SetValue(strength, 52d);
            var painted = await Settled("1200");
            Check(ReferenceEquals(reply, Field(spatial, "renderedPixels")) && ReferenceEquals(previousSource, Field(spatial, "source")),
                "strength-only changes reuse the admitted float reply and developed source");

            Check(await scheduler.WaitAsync(TimeSpan.FromSeconds(5)), "the fixture delays replacement native development");
            try
            {
                Size("900");
                await WaitFor(() => Field(spatial, "pending") is not null && Field(spatial, "source") is null,
                    "The obsolete float source was kept while its replacement waited to develop.");
                Check(Field(spatial, "renderedPixels") is null && Retained() == 0
                    && ReferenceEquals(painted, Field(spatial, "viewerFrame")),
                    "changing resolution releases obsolete float caches before replacement and keeps the visible bitmap");
            }
            finally { scheduler.Release(); }
            await Settled("900");
        }
        finally
        {
            Pick(quality, oldQuality);
            Pick(draft, oldDraft);
            strengthValue.SetValue(strength, oldStrength);
        }
    }

    private static async Task TestNativeRegionalDrag(object panel, object spatial, object viewer, Guid variant)
    {
        var nativeView = Prop(Field(viewer, "attachment")!, "View")!;
        var model = LiveViewerModel(nativeView);
        var nativeVariant = Prop(nativeView, "Variant")!;
        var core = AppDomain.CurrentDomain.GetAssemblies().Single(item => item.GetName().Name == "P1.C1.Core")
            .GetType("P1.C1.Core.ICoreVariant", true)!;
        var crop = core.GetProperty("CropRawUnconstrained")!;
        var originalCrop = crop.GetValue(nativeVariant);
        var rotation = core.GetProperty("Rotation")!;
        var originalRotation = rotation.GetValue(nativeVariant);
        var rawSize = (System.Drawing.Size)Prop(core.GetProperty("CoreImage")!.GetValue(nativeVariant)!, "ImageDimensions")!;
        var fit = model.GetType().GetProperty("ZoomToFit", Flags)!;
        var zoom = model.GetType().GetProperty("DisplayZoom", Flags)!;
        var center = model.GetType().GetProperty("ViewCenter", Flags)!;
        var beforeFit = fit.GetValue(model);
        var beforeZoom = zoom.GetValue(model);
        var beforeCenter = center.GetValue(model);
        var exposure = Field(panel, "exposure")!;
        var exposureValue = exposure.GetType().GetProperty("Value", Flags)!;
        var baseline = (double)exposureValue.GetValue(exposure)!;
        var strength = Field(panel, "strength")!;
        var strengthValue = strength.GetType().GetProperty("Value", Flags)!;
        var beforeStrength = strengthValue.GetValue(strength);
        var compare = (CheckBox)Field(spatial, "showSource")!;
        var beforeCompare = compare.IsChecked;
        var save = (Button)Field(spatial, "savePreview")!;
        var quality = (ComboBox)Field(spatial, "dragPreviewSize")!;
        var beforeQuality = quality.SelectedItem;
        var inputSpace = (ComboBox)Field(spatial, "inputSpace")!;
        var outputSpace = (ComboBox)Field(spatial, "outputSpace")!;
        var beforeInput = inputSpace.SelectedItem;
        var beforeOutput = outputSpace.SelectedItem;
        var opticalValues = (IDictionary)Field(spatial, "values")!;
        var enlargerScale = opticalValues["enlarger-scale"]!;
        var enlargerOffset = opticalValues["enlarger-x"]!;
        var enlargerValue = enlargerScale.GetType().GetProperty("Value", Flags)!;
        var beforeScale = enlargerValue.GetValue(enlargerScale);
        var beforeOffset = enlargerValue.GetValue(enlargerOffset);
        var loading = spatial.GetType().GetField("loading", Flags)!;
        var geometry = viewer.GetType().GetMethod("TryGetDragRegion", Flags)!;
        var host = spatial.GetType().Assembly.GetType("HostImageSource", true)!;
        var readRevision = host.GetMethod("GetRevision", Flags)!;
        var window = Field(spatial, "window")!;
        var results = new List<object>();
        void SelectQuality(object option)
        {
            loading.SetValue(spatial, true);
            try { quality.SelectedItem = option; }
            finally { loading.SetValue(spatial, false); }
        }
        async Task WaitFor(Func<bool> ready, string operation)
        {
            var started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15))
            {
                if (ready()) return;
                await Task.Delay(30);
            }
            throw new TimeoutException("The native regional Viewer did not finish " + operation);
        }

        bool Settled() => save.IsEnabled && Field(spatial, "pendingDraft") is null
            && Field(spatial, "viewerFrame") is BitmapSource frame
            && Field(viewer, "attachment") is { } attachment && ReferenceEquals(Prop(attachment, "PaintedBitmap"), frame)
            && Field(spatial, "source") is { } source && Equals(
                Prop(Prop(Prop(source, "Description")!, "Source")!, "AdjustmentKey"),
                readRevision.Invoke(null, new[] { window, (object)variant }));

        async Task RenderCase(string name, bool allowOneCode = false, bool limitRegionalMemory = false)
        {
            await WaitFor(Settled, name + " baseline");
            var input = Field(spatial, "source")!;
            var width = (int)Prop(input, "Width")!;
            var height = (int)Prop(input, "Height")!;
            var bitmap = (BitmapSource)Field(spatial, "viewerFrame")!;
            var worker = Field(spatial, "renderer")!;
            var processId = Prop(Prop(worker, "LastRender")!, "ProcessId");
            Call(model, "ZoomToPointRelative", new PointF(.5f, .5f), 1.0f);
            await WaitFor(() => geometry.Invoke(viewer, new object?[] { variant, width, height, 1600, null }) is true, name + " native zoom");
            Call(spatial, "BeginSliderDrag");
            BitmapSource? sharp = null;
            var started = Stopwatch.GetTimestamp();
            var startExposure = (double)exposureValue.GetValue(exposure)!;
            var memoryType = spatial.GetType().Assembly.GetType("RenderMemoryBudget", throwOnError: true)!;
            var memory = memoryType.GetProperty("SystemMemory", Flags)!.GetValue(null)!;
            var available = memoryType.GetFields(Flags).Single(field => field.FieldType == typeof(Func<long?>));
            var priorMemory = available.GetValue(memory);
            var sourcePixels = (long)width * height;
            // After the OS reserve this is 80 bytes per source pixel plus
            // 128 MiB. A full reply needs 96 bytes per pixel at the same base.
            var testAvailable = (128L * 1024 * 1024 + sourcePixels * 80) * 8 / 7;
            try
            {
                if (limitRegionalMemory)
                    available.SetValue(memory, (Func<long?>)(() => testAvailable));
                exposureValue.SetValue(exposure, startExposure + (startExposure > 0 ? -.15 : .15));
                await WaitFor(() =>
                {
                    sharp = Prop(Field(viewer, "attachment")!, "PaintedRegion") as BitmapSource;
                    return sharp is not null;
                }, name + " regional paint");
            }
            finally
            {
                if (limitRegionalMemory)
                    available.SetValue(memory, priorMemory);
            }
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Check(sharp is not null && (long)sharp.PixelWidth * sharp.PixelHeight < (long)width * height / 2
                && ReferenceEquals(Field(spatial, "viewerFrame"), bitmap) && ReferenceEquals(Field(spatial, "source"), input)
                && Prop(input, "BitDepth") is 16 && !save.IsEnabled,
                $"{name}: slider changes paint a bounded patch of the same RGB16 source and keep the full preview separate "
                + $"({sharp?.PixelWidth} by {sharp?.PixelHeight} within {width} by {height}, "
                + $"same source {ReferenceEquals(Field(spatial, "source"), input)}, Save enabled {save.IsEnabled})");
            var patch = Field(viewer, "region")!;
            var bounds = (Rectangle)Field(patch, "Item2")!;
            var placement = ReadCropPaint(viewer, spatial);
            var painter = (Visual)Prop(Field(viewer, "attachment")!, "Painter")!;
            Check(placement.ClipMatches && placement.CornerError <= .55
                && UsesRegionalDrawing(painter, sharp!, bounds, placement.Transform, placement.Clip),
                $"{name}: the native WPF drawing uses the exact patch rectangle, affine placement and clip");
            var receipt = Prop(worker, "LastRender")!;
            Check(Equals(Prop(receipt, "ProcessId"), processId) && Prop(receipt, "SourceUploaded") is false
                && Prop(receipt, "PackedDisplay") is true && ReferenceEquals(Field(spatial, "renderer"), worker),
                $"{name}: the painted patch uses the settled worker without resending RAW development");
            // Zooming out exposes pixels beyond the patch. The next native
            // paint must use the full backdrop even before a new render settles.
            fit.SetValue(model, true);
            await WaitFor(() => Prop(Field(viewer, "attachment")!, "PaintedRegion") is null
                && !ImageLayers(painter).Any(image => ReferenceEquals(image, sharp)), name + " zoom-out fallback");
            Check(ReferenceEquals(Field(spatial, "viewerFrame"), bitmap)
                && ImageLayers(painter).Any(image => ReferenceEquals(image, bitmap)),
                $"{name}: zoom-out paints the retained whole image as soon as the patch no longer covers it");
            Call(spatial, "EndSliderDrag");
            await WaitFor(() => Settled() && Field(viewer, "region") is null
                && Field(spatial, "viewerFrame") is BitmapSource settled && !ReferenceEquals(settled, bitmap), "the full settled frame");
            Check(ReferenceEquals(Field(spatial, "source"), input)
                && Field(spatial, "viewerFrame") is BitmapSource full && full.PixelWidth == width && full.PixelHeight == height,
                $"{name}: releasing the slider settles a full bitmap of the same source");
            var complete = (BitmapSource)Field(spatial, "viewerFrame")!;
            var regionalPixels = RegionPixels(sharp!, new Int32Rect(0, 0, bounds.Width, bounds.Height));
            var fullPixels = RegionPixels(complete, new Int32Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            var different = 0;
            var peak = 0;
            var alphaExact = true;
            for (var i = 0; i < regionalPixels.Length; i++)
            {
                var difference = Math.Abs(regionalPixels[i] - fullPixels[i]);
                if (i % 4 == 3)
                    alphaExact &= difference == 0;
                else if (difference != 0)
                {
                    different++;
                    peak = Math.Max(peak, difference);
                }
            }
            Check(alphaExact && (allowOneCode ? peak <= 1 && different <= bounds.Width * bounds.Height * 3 / 1000 : peak == 0),
                $"{name}: the regional drawing matches the settled rectangle with {different} differing RGB codes and peak {peak}");
            results.Add(new
            {
                name, Width = width, Height = height, Region = new { bounds.X, bounds.Y, bounds.Width, bounds.Height },
                SourceBitDepth = 16, WorkerProcessId = processId, FirstObservedRegionalPaintMs = elapsed, placement.CornerError,
                SimulatedAvailableBytes = limitRegionalMemory ? testAvailable : (long?)null,
                Strength = (double)strengthValue.GetValue(strength)! / 100,
                InputEncoding = Prop(inputSpace.SelectedItem!, "Id"), OutputEncoding = Prop(outputSpace.SelectedItem!, "Id"),
                DifferentRgbCodes = different, PeakRgbCodeError = peak, AlphaExact = alphaExact,
            });
            File.WriteAllText(Path.Combine(folder, "regional-drag.json"), JsonSerializer.Serialize(results,
                new JsonSerializerOptions { WriteIndented = true }));
        }

        try
        {
            compare.IsChecked = false;
            strengthValue.SetValue(strength, 100d);
            SelectQuality(quality.Items.Cast<object>().Single(option => Prop(option, "LongEdge") is 1600));
            Call(spatial, "RequestRefresh");
            await RenderCase("original", limitRegionalMemory: true);
            var worker = Field(spatial, "renderer")!;
            if (worker.GetType().GetProperty("SupportsPackedSrgbStrength", Flags)?.GetValue(worker) is true)
            {
                strengthValue.SetValue(strength, 50d);
                await RenderCase("half look strength", allowOneCode: true);
                strengthValue.SetValue(strength, 100d);
                await WaitFor(Settled, "restoring full strength");
            }
            var originalPaint = ReadCropPaint(viewer, spatial);
            var cropShape = Activator.CreateInstance(crop.PropertyType, new PointF(rawSize.Width * .55f, rawSize.Height * .44f),
                new SizeF(rawSize.Width * .62f, rawSize.Height * .56f))!;
            crop.SetValue(nativeVariant, cropShape);
            await WaitFor(() => Settled() && ReadCropPaint(viewer, spatial).Transform != originalPaint.Transform,
                "asymmetric native crop");
            await RenderCase("off-center crop");
            var landscape = (BitmapSource)Field(spatial, "viewerFrame")!;
            core.GetMethod("RotateRight")!.Invoke(nativeVariant, null);
            await WaitFor(() => Settled() && Field(spatial, "viewerFrame") is BitmapSource portrait
                && landscape.PixelWidth == portrait.PixelHeight && Math.Abs(landscape.PixelHeight - portrait.PixelWidth) <= 1,
                "native quarter-turn");
            await RenderCase("rotated crop");
            if (worker.GetType().GetProperty("SupportsPackedEnlargerAlpha", Flags)?.GetValue(worker) is true)
            {
                enlargerValue.SetValue(enlargerScale, 1.2d);
                enlargerValue.SetValue(enlargerOffset, 18d);
                await WaitFor(() => Settled() && Field(spatial, "renderedArguments") is string[] args
                    && Option(args, "--enlarger-scale") == "1.2", "the enlarger transform");
                await RenderCase("enlarged native image");
                enlargerValue.SetValue(enlargerScale, beforeScale);
                enlargerValue.SetValue(enlargerOffset, beforeOffset);
            }
            if (worker.GetType().GetProperty("SupportsPackedColorStrength", Flags)?.GetValue(worker) is true)
            {
                foreach (var (input, output, lookStrength) in new[]
                {
                    ("adobe_rgb", "srgb", 50d),
                    ("prophoto", "linear_rec709", 50d),
                    ("linear_rec2020", "rec709_gamma24", 100d),
                })
                {
                    inputSpace.SelectedItem = inputSpace.Items.Cast<object>().Single(item => Equals(Prop(item, "Id"), input));
                    outputSpace.SelectedItem = outputSpace.Items.Cast<object>().Single(item => Equals(Prop(item, "Id"), output));
                    strengthValue.SetValue(strength, lookStrength);
                    var previous = Field(spatial, "viewerFrame");
                    await WaitFor(() => Settled() && !ReferenceEquals(previous, Field(spatial, "viewerFrame"))
                        && Field(spatial, "renderedArguments") is string[] args
                        && Option(args, "--input-color") == input && Option(args, "--output-color") == output, input + " developed source");
                    await RenderCase(input + " to " + output, allowOneCode: true);
                }
            }
        }
        finally
        {
            Call(spatial, "EndSliderDrag");
            rotation.SetValue(nativeVariant, originalRotation);
            crop.SetValue(nativeVariant, originalCrop);
            exposureValue.SetValue(exposure, baseline);
            enlargerValue.SetValue(enlargerScale, beforeScale);
            enlargerValue.SetValue(enlargerOffset, beforeOffset);
            strengthValue.SetValue(strength, beforeStrength);
            inputSpace.SelectedItem = beforeInput;
            outputSpace.SelectedItem = beforeOutput;
            compare.IsChecked = beforeCompare;
            SelectQuality(beforeQuality);
            zoom.SetValue(model, beforeZoom);
            center.SetValue(model, beforeCenter);
            fit.SetValue(model, beforeFit);
            Call(spatial, "RequestRefresh");
        }

        static string? Option(string[] arguments, string key)
        {
            var index = Array.IndexOf(arguments, key);
            return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
        }
        await WaitFor(Settled, "restoring the original view");
    }

    private static byte[] RegionPixels(BitmapSource bitmap, Int32Rect bounds)
    {
        var stride = checked(bounds.Width * 4);
        var bytes = new byte[checked(stride * bounds.Height)];
        bitmap.CopyPixels(bounds, bytes, stride, 0);
        return bytes;
    }

    private static async Task TestNativeGrainDensityReuse(object panel, object spatial, object viewer)
    {
        var choices = (IDictionary)Field(spatial, "choices")!;
        var grain = (ComboBox)choices["grain-model"]!;
        var previousGrain = grain.SelectedItem;
        var production = grain.Items.Cast<object>().Single(item => Prop(item, "Id") is "production");
        var strength = Field(panel, "strength")!;
        var printExposure = Field(panel, "printExposure")!;
        var strengthValue = strength.GetType().GetProperty("Value", Flags)!;
        var exposureValue = printExposure.GetType().GetProperty("Value", Flags)!;
        var previousStrength = strengthValue.GetValue(strength);
        var previousExposure = (double)exposureValue.GetValue(printExposure)!;
        if (!((UIElement)printExposure).IsEnabled)
            throw new InvalidOperationException("The disposable grain cache fixture requires Print Simulation.");

        async Task<(BitmapSource Bitmap, JsonElement Metrics, double PaintMs)> Edit(Action update)
        {
            var previousFrame = Field(spatial, "viewerFrame");
            var started = Stopwatch.GetTimestamp();
            update();
            do
            {
                if (Field(spatial, "frameCurrent") is true && Field(spatial, "viewerFrame") is BitmapSource current
                    && !ReferenceEquals(current, previousFrame) && Field(viewer, "attachment") is { } attachment
                    && ReferenceEquals(Prop(attachment, "PaintedBitmap"), current)
                    && Field(spatial, "renderer") is { } worker)
                {
                    var paintMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    var result = await (Task<JsonElement?>)Call(worker, "ReadDiagnosticsAsync", CancellationToken.None)!;
                    return (current, result!.Value, paintMs);
                }
                await Task.Delay(15);
            } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(12));
            throw new TimeoutException("The native Viewer did not paint the renderer cache fixture edit.");
        }

        var step = previousExposure > 0 ? -.4 : .4;
        try
        {
            var first = await Edit(() =>
            {
                grain.SelectedItem = production;
                strengthValue.SetValue(strength, 100d);
                exposureValue.SetValue(printExposure, previousExposure + step);
            });
            // Older release fixtures have no grain checkpoint in their worker.
            if (!first.Metrics.TryGetProperty("grainDensityCacheHit", out _)) return;
            var source = Field(spatial, "source")!;
            var worker = Field(spatial, "renderer")!;
            var changed = await Edit(() => exposureValue.SetValue(printExposure, previousExposure + 2 * step));
            var back = await Edit(() => exposureValue.SetValue(printExposure, previousExposure + step));
            Check(Prop(source, "BitDepth") is 16 && ReferenceEquals(source, Field(spatial, "source"))
                && ReferenceEquals(worker, Field(spatial, "renderer")), "native print edits use one developed RGB16 source and worker");
            Check(changed.Metrics.GetProperty("grainDensityCacheHit").GetBoolean()
                && back.Metrics.GetProperty("grainDensityCacheHit").GetBoolean(),
                "the actual Viewer reuses the completed Production grain for print-only edits");
            var area = new Int32Rect(0, 0, first.Bitmap.PixelWidth, first.Bitmap.PixelHeight);
            var original = RegionPixels(first.Bitmap, area);
            Check(!original.AsSpan().SequenceEqual(RegionPixels(changed.Bitmap, area))
                && original.AsSpan().SequenceEqual(RegionPixels(back.Bitmap, area)),
                "the drawn print edit changes the image and returning to the original setting restores its exact pixels");
            File.WriteAllText(Path.Combine(folder, "native-grain-density.json"), JsonSerializer.Serialize(new
            {
                area.Width, area.Height, SourceBitDepth = 16,
                First = new { first.PaintMs, first.Metrics },
                Warmer = new { changed.PaintMs, changed.Metrics },
                Return = new { back.PaintMs, back.Metrics },
            }, new JsonSerializerOptions { WriteIndented = true }));
            if (back.Metrics.TryGetProperty("scannerBaseCacheHit", out _))
                await TestScannerReuse();
        }
        finally
        {
            grain.SelectedItem = previousGrain;
            strengthValue.SetValue(strength, previousStrength);
            exposureValue.SetValue(printExposure, previousExposure);
        }

        async Task TestScannerReuse()
        {
            var enabled = (CheckBox)((IDictionary)Field(spatial, "toggles")!)["scanner-enabled"]!;
            var values = (IDictionary)Field(spatial, "values")!;
            var ids = new[] { "scanner-mtf", "scanner-unsharp-radius", "scanner-unsharp-amount", "scanner-glare" };
            var sliders = ids.Select(id => values[id]!).Select(control => (Control: control,
                Property: control.GetType().GetProperty("Value", Flags)!, Previous: Prop(control, "Value"))).ToArray();
            var previousEnabled = enabled.IsChecked;
            void Set(int index, double value) => sliders[index].Property.SetValue(sliders[index].Control, value);
            static bool Hit(JsonElement metrics, string key) => metrics.GetProperty(key).GetBoolean();
            try
            {
                var initial = await Edit(() =>
                {
                    enabled.IsChecked = true;
                    Set(0, 15d);
                    Set(1, 60d);
                    Set(2, .45d);
                    Set(3, .03d);
                });
                var source = Field(spatial, "source")!;
                var worker = Field(spatial, "renderer")!;
                var amount = await Edit(() => Set(2, 2.4d));
                var returned = await Edit(() => Set(2, .45d));
                var radius = await Edit(() => Set(1, 48d));
                var mtf = await Edit(() => Set(0, 50d));
                var hasPostPrintCache = mtf.Metrics.TryGetProperty("postPrintCacheHit", out _);
                var glare = hasPostPrintCache ? await Edit(() => Set(3, .07d)) : mtf;
                Check(Prop(source, "BitDepth") is 16 && ReferenceEquals(source, Field(spatial, "source"))
                    && ReferenceEquals(worker, Field(spatial, "renderer")), "native scanner edits use one developed RGB16 source and worker");
                Check(new[] { amount, returned }.All(frame => Hit(frame.Metrics, "scannerBaseCacheHit")
                    && Hit(frame.Metrics, "scannerUnsharpCacheHit")), "native sharpening amount reuses the scanner base and sharpening blur");
                Check(Hit(radius.Metrics, "scannerBaseCacheHit") && !Hit(radius.Metrics, "scannerUnsharpCacheHit")
                    && !Hit(mtf.Metrics, "scannerBaseCacheHit"), "native sharpening radius rebuilds only the blur and an MTF edit invalidates the base");
                var area = new Int32Rect(0, 0, initial.Bitmap.PixelWidth, initial.Bitmap.PixelHeight);
                var original = RegionPixels(initial.Bitmap, area);
                Check(!original.AsSpan().SequenceEqual(RegionPixels(amount.Bitmap, area))
                    && original.AsSpan().SequenceEqual(RegionPixels(returned.Bitmap, area)),
                    "the actual scanner edit changes the painted image and restores it pixel for pixel");
                if (hasPostPrintCache)
                {
                    Check(Hit(mtf.Metrics, "postPrintCacheHit") && Hit(glare.Metrics, "postPrintCacheHit")
                        && !Hit(glare.Metrics, "scannerBaseCacheHit")
                        && !RegionPixels(mtf.Bitmap, area).AsSpan().SequenceEqual(RegionPixels(glare.Bitmap, area)),
                        "native MTF and glare edits reuse the print image and paint the changed optical result");
                }
                File.WriteAllText(Path.Combine(folder, "native-scanner-cache.json"), JsonSerializer.Serialize(new
                {
                    area.Width, area.Height, SourceBitDepth = 16,
                    Initial = new { initial.PaintMs, initial.Metrics },
                    Amount = new { amount.PaintMs, amount.Metrics },
                    Return = new { returned.PaintMs, returned.Metrics },
                    Radius = new { radius.PaintMs, radius.Metrics },
                    Mtf = new { mtf.PaintMs, mtf.Metrics },
                    Glare = new { glare.PaintMs, glare.Metrics },
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            finally
            {
                foreach (var slider in sliders) slider.Property.SetValue(slider.Control, slider.Previous);
                enabled.IsChecked = previousEnabled;
            }
        }
    }

    private static bool UsesRegionalDrawing(Visual visual, BitmapSource bitmap, Rectangle bounds, Matrix transform, Rect clip)
    {
        var destination = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        if (Matches(VisualTreeHelper.GetDrawing(visual), false, false)) return true;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
            if (VisualTreeHelper.GetChild(visual, index) is Visual child && UsesRegionalDrawing(child, bitmap, bounds, transform, clip))
                return true;
        return false;

        bool Matches(Drawing? drawing, bool matchedTransform, bool matchedClip)
        {
            if (drawing is ImageDrawing image)
                return ReferenceEquals(image.ImageSource, bitmap) && image.Rect == destination && matchedTransform && matchedClip;
            if (drawing is not DrawingGroup group) return false;
            matchedTransform |= group.Transform?.Value == transform;
            matchedClip |= group.ClipGeometry is RectangleGeometry rectangle && rectangle.Rect == clip;
            return group.Children.Any(child => Matches(child, matchedTransform, matchedClip));
        }
    }

    private static async Task TestNativeAutoQualityMotion(object spatial, object viewer, Guid variant)
    {
        var model = LiveViewerModel(Prop(Field(viewer, "attachment")!, "View")!);
        var fit = model.GetType().GetProperty("ZoomToFit", Flags)!;
        var zoom = model.GetType().GetProperty("DisplayZoom", Flags)!;
        var center = model.GetType().GetProperty("ViewCenter", Flags)!;
        var beforeFit = (bool)fit.GetValue(model)!;
        var beforeZoom = (float)zoom.GetValue(model)!;
        var beforeCenter = (PointF)center.GetValue(model)!;
        var nativeViewer = Prop(Field(spatial, "window")!, "Viewer")!;
        var grid = (FrameworkElement)Prop(nativeViewer, "VariantGridView")!;
        var previousMaxWidth = grid.MaxWidth;
        var previousMaxHeight = grid.MaxHeight;
        var start = Stopwatch.GetTimestamp();
        double Projection() => Call(viewer, "ProjectedLongEdge", variant) as double? ?? 0;
        double initialProjection = Projection();
        async Task<(object Frame, int Edge)> WaitForTier(Func<double, int, bool> accepts)
        {
            var wait = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(wait) < TimeSpan.FromSeconds(18))
            {
                if (Field(spatial, "frameCurrent") is true && Prop(viewer, "HasPainted") is true
                    && Field(spatial, "source") is { } frame && Field(spatial, "sourceSize") is string size
                    && Equals(Prop(spatial, "ViewerRenderSize"), size)
                    && int.TryParse(size, CultureInfo.InvariantCulture, out var edge) && accepts(Projection(), edge))
                    return (frame, edge);
                await Task.Delay(65);
            }
            throw new TimeoutException($"Auto did not settle to the new native Viewer tier. Native zoom {zoom.GetValue(model)}, " +
                $"projection {Projection():F1}, source {Field(spatial, "sourceSize")}.");
        }
        try
        {
            fit.SetValue(model, true);
            grid.SetCurrentValue(FrameworkElement.MaxWidthProperty, 640d);
            grid.SetCurrentValue(FrameworkElement.MaxHeightProperty, 460d);
            var small = await WaitForTier((projection, edge) => projection is > 0 and < 1300 && edge <= 1600);
            var smallProjection = Projection();
            grid.SetCurrentValue(FrameworkElement.MaxWidthProperty, previousMaxWidth);
            grid.SetCurrentValue(FrameworkElement.MaxHeightProperty, previousMaxHeight);
            Call(model, "ZoomToPointRelative", new PointF(.5f, .5f), 1.0f);
            var large = await WaitForTier((projection, edge) => projection > 4200 && edge == 4096);
            Check(small.Edge < large.Edge && !ReferenceEquals(small.Frame, large.Frame)
                && Prop(small.Frame, "BitDepth") is 16 && Prop(large.Frame, "BitDepth") is 16,
                "Auto uses a smaller RGB16 source in the resized native Viewer and develops a new RGB16 frame when zoom crosses the upper tier");
            var largeProjection = Projection();
            var bitmap = Field(spatial, "viewerFrame");
            var transform = (Matrix)Prop(Prop(Field(viewer, "attachment")!, "Geometry")!, "Transform")!;
            var viewCenter = (PointF)center.GetValue(model)!;
            center.SetValue(model, new PointF(viewCenter.X + 110, viewCenter.Y - 80));
            var panWait = Stopwatch.GetTimestamp();
            while (true)
            {
                if (Field(viewer, "attachment") is { } attachment && Prop(attachment, "Geometry") is { } geometry
                    && Prop(geometry, "Transform") is Matrix current
                    && Math.Abs(current.OffsetX - transform.OffsetX) + Math.Abs(current.OffsetY - transform.OffsetY) > 8)
                    break;
                if (Stopwatch.GetElapsedTime(panWait) > TimeSpan.FromSeconds(8))
                    throw new TimeoutException("The native Auto Viewer did not apply the pan.");
                await Task.Delay(50);
            }
            await Task.Delay(950);
            Check(Math.Abs(Projection() - largeProjection) < .05 && ReferenceEquals(bitmap, Field(spatial, "viewerFrame"))
                && ReferenceEquals(large.Frame, Field(spatial, "source")),
                "Auto pans the film overlay without redeveloping or reprocessing at the same projection");
            File.AppendAllText(Path.Combine(folder, "host-smoke.log"),
                $"Auto Viewer native zoom {smallProjection:F0} to {largeProjection:F0} projected pixels, " +
                $"tiers {small.Edge} to {large.Edge}, including stable pan in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms." + Environment.NewLine);
        }
        finally
        {
            grid.SetCurrentValue(FrameworkElement.MaxWidthProperty, previousMaxWidth);
            grid.SetCurrentValue(FrameworkElement.MaxHeightProperty, previousMaxHeight);
            zoom.SetValue(model, beforeZoom);
            center.SetValue(model, beforeCenter);
            fit.SetValue(model, beforeFit);
        }
        await WaitForTier((projection, _) => Math.Abs(projection - initialProjection) < .05);
    }

    private static async Task TestNativePresentationMotion(object spatial, object viewer, Guid variant, object source)
    {
        var paintWait = Stopwatch.GetTimestamp();
        while (Prop(viewer, "HasPainted") is not true)
        {
            if (Stopwatch.GetElapsedTime(paintWait) >= TimeSpan.FromSeconds(12))
                throw new InvalidOperationException("The manual-resolution Viewer was not painted before the motion test.");
            await Task.Delay(75);
        }
        var attachment = Field(viewer, "attachment")!;
        var model = LiveViewerModel(Prop(attachment, "View")!);
        var fit = model.GetType().GetProperty("ZoomToFit", Flags)!;
        var zoom = model.GetType().GetProperty("DisplayZoom", Flags)!;
        var center = model.GetType().GetProperty("ViewCenter", Flags)!;
        var beforeFit = (bool)fit.GetValue(model)!;
        var beforeZoom = (float)zoom.GetValue(model)!;
        var beforeCenter = (PointF)center.GetValue(model)!;
        var worker = Field(spatial, "renderer")!;
        var bitmap = Field(spatial, "viewerFrame")!;
        Matrix Transform() => (Matrix)Prop(Prop(Field(viewer, "attachment")!, "Geometry")!, "Transform")!;
        double Projected() => (double)Call(viewer, "ProjectedLongEdge", variant)!;
        async Task<int> RenderSequence()
        {
            var diagnostic = await (Task<JsonElement?>)Call(worker, "ReadDiagnosticsAsync", CancellationToken.None)!;
            return diagnostic!.Value.GetProperty("renderSequence").GetInt32();
        }
        var before = Transform();
        var beforeProjected = Projected();
        var sequence = await RenderSequence();
        async Task WaitForPresentation(Func<Matrix, bool> predicate, string operation)
        {
            var started = Stopwatch.GetTimestamp();
            do
            {
                if (Field(viewer, "attachment") is { } live && Prop(live, "Geometry") is not null
                    && Prop(viewer, "HasPainted") is true && predicate(Transform())) return;
                await Task.Delay(75);
            } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(12));
            throw new InvalidOperationException($"Native {operation} did not update the film drawing geometry. Zoom {zoom.GetValue(model)}, centre {center.GetValue(model)}.");
        }
        async Task VerifySameRender(string operation)
        {
            await Task.Delay(550);
            var same = ReferenceEquals(Field(spatial, "source"), source)
                && ReferenceEquals(Field(spatial, "viewerFrame"), bitmap)
                && ReferenceEquals(Field(spatial, "renderer"), worker)
                && await RenderSequence() == sequence;
            Check(same, $"native {operation} reused the exact high-depth source, film bitmap and worker generation at manual resolution");
        }
        try
        {
            var maxZoom = (float)Prop(model, "ZoomMaximum")!;
            var nextZoom = Math.Min(maxZoom, Math.Max(1.0f, beforeZoom * 1.5f));
            Call(model, "ZoomToPointRelative", new PointF(.5f, .5f), nextZoom);
            await WaitForPresentation(matrix => matrix != before && Projected() > beforeProjected * 1.1, "zoom");
            await VerifySameRender("zoom");
            var zoomed = Transform();
            var zoomedProjected = Projected();
            var viewCenter = (PointF)center.GetValue(model)!;
            var canvas = Prop(model, "CanvasSize")!;
            var horizontal = Convert.ToSingle(Prop(canvas, "Width")) * .1f;
            var vertical = Convert.ToSingle(Prop(canvas, "Height")) * .07f;
            center.SetValue(model, new PointF(viewCenter.X + horizontal, viewCenter.Y - vertical));
            await WaitForPresentation(matrix => Math.Abs(matrix.OffsetX - zoomed.OffsetX) + Math.Abs(matrix.OffsetY - zoomed.OffsetY) > 8, "pan");
            Check(Math.Abs(Projected() - zoomedProjected) < 1e-5, "native pan changes the Viewer translation and retains its projected size");
            await VerifySameRender("pan");
            var panned = Transform();
            File.AppendAllText(Path.Combine(folder, "host-smoke.log"),
                $"Native Viewer motion: projection {beforeProjected:F2} to {zoomedProjected:F2} px, " +
                $"pan offset {panned.OffsetX - zoomed.OffsetX:F2} by {panned.OffsetY - zoomed.OffsetY:F2} px, " +
                $"unchanged worker render sequence {sequence}." + Environment.NewLine);
        }
        finally
        {
            zoom.SetValue(model, beforeZoom);
            center.SetValue(model, beforeCenter);
            fit.SetValue(model, beforeFit);
        }
        await WaitForPresentation(_ => Math.Abs(Projected() - beforeProjected) < 0.05, "zoom restoration");
        Check(ReferenceEquals(Field(spatial, "viewerFrame"), bitmap), "restoring the native viewport preserves the same film bitmap");
    }
}
