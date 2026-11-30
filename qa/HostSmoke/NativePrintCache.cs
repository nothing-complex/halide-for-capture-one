using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private static async Task MeasureNativePrintCache(object panel, object spatial)
    {
        var selection = new FixtureSelection(panel);
        var viewer = Field(spatial, "viewer")!;
        var slider = Field(panel, "printExposure")!;
        var exposure = slider.GetType().GetProperty("Value", Flags)!;
        var rows = new List<object>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        var stop = timeout.Token;
        void Choose(ComboBox box, string id) => box.SelectedItem = OpticalOption(box, id);

        foreach (var format in new[] { "NEF", "CR3", "RAF" })
        {
            var variant = selection.Variants.First(id => selection.Format(id) == format);
            selection.Select(variant, variant);
            ((CheckBox)Field(panel, "enableSpektraFilm")!).IsChecked = true;
            Choose((ComboBox)Field(panel, "mode")!, "print");
            Choose((ComboBox)Field(spatial, "previewSize")!, "2048");
            Choose((ComboBox)((IDictionary)Field(spatial, "choices")!)["grain-model"]!, "production");
            var strength = Field(panel, "strength")!;
            strength.GetType().GetProperty("Value", Flags)!.SetValue(strength, 100d);
            exposure.SetValue(slider, 0d);
            await Painted(null);
            var source = Field(spatial, "source")!;
            var worker = Field(spatial, "renderer")!;
            var width = (int)Prop(source, "Width")!;
            var height = (int)Prop(source, "Height")!;
            var rgba = (byte[])Prop(source, "FloatBytes")!;
            var args = ((string[])Field(spatial, "renderedArguments")!).ToArray();
            var seed = Array.IndexOf(args, "--grain-seed");
            Check(seed >= 0 && Prop(source, "BitDepth") is 16 && Math.Max(width, height) == 2048,
                $"{format} has a settled RGB16 source and Production Grain settings");
            var referenceSeed = int.Parse(args[seed + 1], CultureInfo.InvariantCulture);
            string? expectedHash = null;
            foreach (var hit in new[] { false, true, true, false })
            {
                // Prime only the worker between measured gestures. Both cases
                // time the same print-slider edit from 0 to +0.4 on the same source.
                args[seed + 1] = (hit ? referenceSeed : referenceSeed ^ 1).ToString(CultureInfo.InvariantCulture);
                await ((Task<byte[]>)Call(worker, "RenderAsync", width, height, rgba, args, stop, true)!).WaitAsync(stop);
                var previous = Field(spatial, "viewerFrame");
                var started = Stopwatch.GetTimestamp();
                exposure.SetValue(slider, .4d);
                var bitmap = await Painted(previous);
                var milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var metrics = (await (Task<JsonElement?>)Call(worker, "ReadDiagnosticsAsync", stop)!)!.Value;
                var actualHit = metrics.GetProperty("grainDensityCacheHit").GetBoolean();
                var hash = Convert.ToHexString(SHA256.HashData(RegionPixels(bitmap, new Int32Rect(0, 0, width, height))));
                expectedHash ??= hash;
                Check(actualHit == hit && hash == expectedHash && ReferenceEquals(source, Field(spatial, "source"))
                    && ReferenceEquals(worker, Field(spatial, "renderer")), $"{format} painted the same target with grain cache hit={hit}");
                rows.Add(new { format, width, height, grainCacheHit = hit, editToPaintMs = milliseconds, displaySha256 = hash });
                File.WriteAllText(Path.Combine(folder, "native-print-cache.json"), JsonSerializer.Serialize(rows));
                exposure.SetValue(slider, 0d);
                await Painted(bitmap);
            }

            async Task<BitmapSource> Painted(object? previous)
            {
                while (true)
                {
                    stop.ThrowIfCancellationRequested();
                    if (Field(spatial, "frameCurrent") is true && Field(spatial, "sourceSize") is "2048"
                        && Field(spatial, "source") is { } current && Prop(current, "Description") is { } description
                        && Equals(Prop(Prop(description, "Source")!, "VariantId"), variant)
                        && Field(spatial, "viewerFrame") is BitmapSource image && !ReferenceEquals(previous, image)
                        && Field(viewer, "attachment") is { } attachment && ReferenceEquals(image, Prop(attachment, "PaintedBitmap")))
                        return image;
                    await Task.Delay(5, stop);
                }
            }
        }
    }
}
