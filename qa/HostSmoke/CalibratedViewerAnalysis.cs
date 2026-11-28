using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private static async Task TestCalibratedViewerAnalysis(Type hook, object panel, object spatial, string chart)
    {
        var directory = Path.GetDirectoryName(chart)!;
        using var definition = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "reference.json")));
        var reference = definition.RootElement;
        var rawHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(chart)));
        Check(string.Equals(reference.GetProperty("rawSha256").GetString(), rawHash, StringComparison.OrdinalIgnoreCase),
            "the imported Bayer chart matches the generator's sensor reference");
        var width = reference.GetProperty("width").GetInt32();
        var height = reference.GetProperty("height").GetInt32();
        var patches = reference.GetProperty("patches").EnumerateArray().Select(patch =>
            (Center: patch.GetProperty("center").EnumerateArray().Select(axis => axis.GetInt32()).ToArray(),
             Sensor: patch.GetProperty("cameraChannelCodes").EnumerateArray().Select(code => code.GetInt32()).ToArray())).ToArray();
        Check(patches.Length == 24 && patches.All(patch => patch.Center.Length == 2 && patch.Sensor.Length == 3),
            "the reference has 24 measured neutral and coloured sensor patches");

        var viewer = Field(spatial, "viewer")!;
        var analysis = Field(spatial, "histogram")!;
        var section = (Expander)Prop(analysis, "Section")!;
        var mark = (CheckBox)Field(analysis, "markHighlights")!;
        var compare = (CheckBox)Field(spatial, "showSource")!;
        var master = (CheckBox)Field(panel, "enableSpektraFilm")!;
        var resolution = (ComboBox)Field(spatial, "previewSize")!;
        var exposure = Field(panel, "exposure")!;
        var ev = exposure.GetType().GetProperty("Value", Flags)!;
        var oldEv = ev.GetValue(exposure);
        var oldResolution = resolution.SelectedItem;
        var oldMaster = master.IsChecked;
        var oldCompare = compare.IsChecked;
        var palette = hook.GetField("owner", Flags)!.GetValue(null)!;
        var previousTab = Prop(palette, "Current");
        var tab = hook.GetField("tab", Flags)!.GetValue(null)!;
        var select = hook.GetMethod("SelectTab", Flags)!;
        var app = AppDomain.CurrentDomain.GetAssemblies().Single(assembly => assembly.GetName().Name == "CaptureOne");
        var program = app.GetType("P1.C1.Program", true)!;
        var documents = program.GetProperty("DocumentManager", Flags)!.GetValue(null)!;
        var nativeHistogram = Call(documents, "GetDocumentHistogram", Field(panel, "document"))!;
        var nativeGraphType = app.GetType("P1.C1.Tools.Histogram.HistogramToolViewModel", true)!;
        var nativeGraphModes = (IDictionary)nativeGraphType.GetField("s_channelToHistogram", Flags)!.GetValue(null)!;
        var nativeGraphMode = nativeGraphModes.Values.Cast<object>().Single();

        try
        {
            select.Invoke(null, [palette, tab]);
            resolution.SelectedItem = resolution.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "720");
            master.IsChecked = true;
            Call(spatial, "SetEnabled", true);
            compare.IsChecked = true;
            section.IsExpanded = true;
            mark.IsChecked = true;
            var source = await Observe("source", previous: null);
            compare.IsChecked = false;
            ev.SetValue(exposure, 2.5);
            var film = await Observe("film", source.Image);

            var hueShift = Enumerable.Range(14, 10).Select(index =>
            {
                var a = source.Patches[index].PreviewRgb;
                var b = film.Patches[index].PreviewRgb;
                return a.Zip(b, (left, right) => Math.Abs(left / (double)Math.Max(1, a.Sum())
                    - right / (double)Math.Max(1, b.Sum()))).Max();
            }).Max();
            var nativeDrift = source.Patches.Zip(film.Patches, (a, b) =>
                a.CaptureOneRgb.Zip(b.CaptureOneRgb, (left, right) => Math.Abs(left - right)).Max()).Max();
            var nativeHistogramDelta = source.NativeBins.Zip(film.NativeBins, (left, right) =>
                left.Zip(right, (a, b) => Math.Abs((long)a - b)).Sum()).Sum();
            File.WriteAllText(Path.Combine(directory, "viewer-analysis.json"), JsonSerializer.Serialize(new
            {
                rawHash, chartWidth = width, chartHeight = height, filmExposureEv = 2.5,
                patchCount = patches.Length, hueShift, nativeDrift, nativeHistogramDelta,
                stages = new[] { Report(source), Report(film) },
            }, new JsonSerializerOptions { WriteIndented = true }));
            Check(hueShift >= .07 || Math.Abs(source.ClippedPixels - film.ClippedPixels) >= 500,
                "the settled film visibly changes chart hue or highlight clipping at calibrated locations");
            Check(nativeDrift <= .002f && nativeHistogramDelta == 0,
                "Capture One's actual RGB readouts and Histogram service stay on the same native development when film is shown");
            Check(source.IndependentBins.Zip(film.IndependentBins, (left, right) => !left.SequenceEqual(right)).All(changed => changed),
                "all three film histogram distributions change with the visible frame");
            using var report = JsonDocument.Parse((string)Call(panel, "BuildSupportDetails")!);
            var presentation = report.RootElement.GetProperty("ViewerPresentation");
            Check(report.RootElement.GetProperty("SchemaVersion").GetInt32() == 4
                && presentation.GetProperty("SpektrafilmAnalysisInput").GetString() == "SettledViewerPreview"
                && presentation.GetProperty("CaptureOneAnalysisInput").GetString() == "CaptureOneDevelopment"
                && !presentation.GetRawText().Contains(chart, StringComparison.OrdinalIgnoreCase),
                "redacted support details distinguish real host analysis from Spektrafilm's display-only analysis");
            File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} licensed calibrated Viewer analysis assertions");
        }
        finally
        {
            mark.IsChecked = false;
            section.IsExpanded = false;
            compare.IsChecked = oldCompare;
            ev.SetValue(exposure, oldEv);
            resolution.SelectedItem = oldResolution;
            master.IsChecked = oldMaster;
            select.Invoke(null, [palette, previousTab]);
        }

        async Task<ChartStage> Observe(string name, BitmapSource? previous)
        {
            var wait = Stopwatch.GetTimestamp();
            BitmapSource? image = null;
            object? histogram = null;
            while (Stopwatch.GetElapsedTime(wait) < TimeSpan.FromSeconds(22))
            {
                if (Field(spatial, "frameCurrent") is true && Prop(viewer, "HasPainted") is true
                    && Field(spatial, "viewerFrame") is BitmapSource candidate && !ReferenceEquals(candidate, previous)
                    && ReferenceEquals(Field(analysis, "frame"), candidate)
                    && Prop(analysis, "Histogram") is { } current && Prop(current, "HighlightMask") is BitmapSource)
                {
                    image = candidate;
                    histogram = current;
                    break;
                }
                await Task.Delay(70);
            }
            Check(image is { PixelWidth: 720, PixelHeight: 480 } && histogram is not null
                && Prop(Field(spatial, "source")!, "BitDepth") is 16, $"{name} is a settled 720 × 480 preview from native RGB16");
            var attachment = Field(viewer, "attachment")!;
            var painter = (Visual)Prop(attachment, "Painter")!;
            var view = Prop(attachment, "View")!;
            var physical = (Matrix)Prop(Prop(attachment, "Geometry")!, "Transform")!;
            var dpi = VisualTreeHelper.GetDpi(painter);
            var mask = Prop(histogram!, "HighlightMask");
            bool MaskPainted()
            {
                var drawn = ImageLayers(painter).ToArray();
                var frameIndex = Array.FindIndex(drawn, layer => ReferenceEquals(layer, image));
                return frameIndex >= 0 && Array.FindIndex(drawn, layer => ReferenceEquals(layer, mask)) > frameIndex;
            }
            var paintWait = Stopwatch.GetTimestamp();
            while (!MaskPainted() && Stopwatch.GetElapsedTime(paintWait) < TimeSpan.FromSeconds(5))
                await Task.Delay(50);
            Check(MaskPainted(), $"{name} and its clipping mask are present in actual WPF paint order");

            var data = new byte[image!.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(data, image.PixelWidth * 4, 0);
            var bins = new[] { new int[256], new int[256], new int[256] };
            var clipped = 0;
            for (var i = 0; i < data.Length; i += 4)
            {
                if (data[i + 3] == 0) continue;
                for (var channel = 0; channel < 3; channel++) bins[channel][data[i + 2 - channel]]++;
                if (data[i] == 255 || data[i + 1] == 255 || data[i + 2] == 255) clipped++;
            }
            Check(new[] { "Red", "Green", "Blue" }.Select((channel, index) =>
                    ((int[])Prop(histogram!, channel)!).SequenceEqual(bins[index])).All(equal => equal)
                && Equals(Prop(histogram!, "HighlightCount"), clipped), $"{name} histogram bins and clipped-pixel count exactly match the painted bitmap");

            var nativeWait = Stopwatch.GetTimestamp();
            while (Prop(view, "IsWaitingForBestQualityRenderSoDontDoReadouts") is true
                && Stopwatch.GetElapsedTime(nativeWait) < TimeSpan.FromSeconds(12))
                await Task.Delay(70);
            var measurements = new ChartPatch[patches.Length];
            for (var i = 0; i < patches.Length; i++)
            {
                var (center, sensor) = patches[i];
                var x = center[0] * image.PixelWidth / width;
                var y = center[1] * image.PixelHeight / height;
                var pointer = physical.Transform(new Point(x + .5, y + .5));
                var picked = Call(viewer, "ReadPixel", new Point(pointer.X / dpi.DpiScaleX, pointer.Y / dpi.DpiScaleY));
                var offset = (y * image.PixelWidth + x) * 4;
                int[] codes = [data[offset + 2], data[offset + 1], data[offset]];
                Check(picked is not null && ReferenceEquals(Prop(picked, "Frame"), image)
                    && Equals(Prop(picked, "X"), x) && Equals(Prop(picked, "Y"), y)
                    && new[] { "Red", "Green", "Blue" }.Select((channel, index) =>
                        Convert.ToInt32(Prop(picked, channel)) == codes[index]).All(equal => equal),
                    $"{name} patch {i + 1} picker matches the exact painted sRGB pixel");
                Call(view, "PerformRgbReadouts", new System.Drawing.Point((int)Math.Round(pointer.X), (int)Math.Round(pointer.Y)));
                var settings = Prop(view, "VariantSettings")!;
                var rgb = Prop(settings, "ColorFinal");
                if (rgb is null || Prop(settings, "ColorReadout") is null)
                    throw new InvalidOperationException($"Capture One did not produce a native colour readout for {name} patch {i + 1}.");
                var values = new[] { "r", "g", "b" }.Select(channel => (float)Field(rgb, channel)!).ToArray();
                Check(values.All(float.IsFinite), $"{name} patch {i + 1} also has a valid native Capture One readout");
                measurements[i] = new(center, sensor, [x, y], codes, values);
            }
            var nativeBins = await ReadNativeChartHistogram(nativeHistogram, nativeGraphMode);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var output = File.Create(Path.Combine(directory, name + "-painted-frame.png"))) encoder.Save(output);
            return new(name, image, measurements, bins, nativeBins, clipped);
        }

        static object Report(ChartStage stage) => new
        {
            stage.Name, stage.Patches, previewBins = stage.IndependentBins,
            captureOneBins = stage.NativeBins, stage.ClippedPixels,
        };
    }

    private static async Task<int[][]> ReadNativeChartHistogram(object manager, object graphMode)
    {
        var addListener = manager.GetType().GetMethod("AddListener", Flags)!;
        var tap = new ChartHistogramTap();
        var callback = typeof(ChartHistogramTap).GetMethod(nameof(ChartHistogramTap.OnChanged), Flags)!
            .CreateDelegate(addListener.GetParameters()[1].ParameterType, tap);
        using var subscription = (IDisposable)addListener.Invoke(manager, [graphMode, callback])!;
        return await tap.Ready.Task.WaitAsync(TimeSpan.FromSeconds(18));
    }

    private sealed class ChartHistogramTap
    {
        internal TaskCompletionSource<int[][]> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void OnChanged(object? sender, object args)
        {
            try
            {
                var histogram = Prop(args, "HistogramData")!;
                var bins = new[] { "R", "G", "B" }.Select(channel => (int[]?)Field(histogram, channel)).ToArray();
                if (bins.All(channel => channel is { Length: > 0 } && channel.Any(value => value > 0)))
                    Ready.TrySetResult(bins.Select(channel => (int[])channel!.Clone()).ToArray());
            }
            catch (Exception error) { Ready.TrySetException(error); }
        }
    }

    private sealed record ChartPatch(int[] SensorCenter, int[] SensorCodes, int[] PreviewCenter, int[] PreviewRgb, float[] CaptureOneRgb);
    private sealed record ChartStage(string Name, BitmapSource Image, ChartPatch[] Patches, int[][] IndependentBins, int[][] NativeBins,
        int ClippedPixels);
}
