using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private sealed record NativeLookParityFrame(string RawFormat, string Mode, Guid Variant, int Width, int Height, int SourceDepth,
        string LookSha256, string[] Arguments, string SourceProfile, string SourceSha256, string DisplaySha256);

    private static async Task TestNativeLookParity(object panel, object spatial, object store, string baseline)
    {
        var selections = new FixtureSelection(panel);
        var picker = (ComboBox)Field(spatial, "previewSize")!;
        var viewer = Field(spatial, "viewer")!;
        var variantLook = panel.GetType().Assembly.GetType("VariantLook", throwOnError: true)!;
        var invalidate = panel.GetType().GetMethod("InvalidateLookSelection", Flags);
        var oldSelection = panel.GetType().GetField("displayedVariant", Flags);
        var results = new List<NativeLookParityFrame>();
        var receipt = Path.Combine(folder, "native-look-parity.json");
        var recordSources = Environment.GetEnvironmentVariable("SPEKTRAFILM_HOST_RECORD_LOOK_SOURCES") == "1";
        picker.SelectedItem = picker.Items.Cast<object>().Single(item => Equals(Prop(item, "Id"), "native"));

        foreach (var format in new[] { "DNG", "NEF" })
        {
            var variant = selections.Variants.Single(id => selections.Format(id) == format);
            selections.Select(variant, variant);
            foreach (var mode in new[] { "print", "scan", "scan-inverted" })
            {
                var bytes = File.ReadAllBytes(Path.Combine(baseline, "renderer-look-" + mode + ".json"));
                var saved = JsonSerializer.Deserialize(bytes, variantLook)!;
                Check(Prop(saved, "Version") is 1 && Prop(saved, "Enabled") is true,
                    "the published look is an enabled version-one saved variant");
                Call(store, "Queue", variant, saved);
                Call(store, "FlushVariant", variant);
                if (invalidate is not null) invalidate.Invoke(panel, null);
                else (oldSelection ?? throw new InvalidOperationException("Could not reload the published panel.")).SetValue(panel, null);
                Call(panel, "SyncSelection");
                var displayed = Call(panel, "CaptureLook")!;
                Check(DisplayedVariant(panel) == variant
                    && JsonNode.DeepEquals(JsonNode.Parse(bytes), JsonSerializer.SerializeToNode(displayed, variantLook)),
                    $"{format} {mode} reloads every published saved setting into the selected tool");
                var options = (string[])Call(spatial, "RendererOptions", Call(panel, "CurrentSettings"),
                    "srgb", "srgb", false, false)!;
                var (source, frame, profile) = await WaitForPaint(variant, options);
                var depth = (int)Prop(source, "BitDepth")!;
                var width = (int)Prop(source, "Width")!;
                var height = (int)Prop(source, "Height")!;
                Check(depth == 16 && width == frame.PixelWidth && height == frame.PixelHeight && (long)width * height > 20_000_000,
                    $"{format} {mode} paints the matching full-resolution RGB16 source");
                var pixels = (byte[])Prop(source, "FloatBytes")!;
                if (recordSources && mode == "print")
                {
                    using var stream = new FileStream(Path.Combine(folder, $"source-{format}.rgba32f"), FileMode.CreateNew);
                    stream.Write(pixels);
                }
                results.Add(new(format, mode, variant, width, height, depth, Convert.ToHexString(SHA256.HashData(bytes)), options,
                    profile, Convert.ToHexString(SHA256.HashData(pixels)), HashDisplay(frame)));
                File.WriteAllText(receipt, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} full-resolution native look checks");

        async Task<(object Source, BitmapSource Frame, string Profile)> WaitForPaint(Guid variant, string[] options)
        {
            var started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(45))
            {
                if (Field(spatial, "frameCurrent") is true && Field(spatial, "sourceSize") is "native"
                    && Field(spatial, "renderedArguments") is string[] rendered && rendered.SequenceEqual(options)
                    && Field(spatial, "source") is { } source && Prop(source, "Description") is { } description
                    && Prop(description, "Source") is { } identity && Equals(Prop(identity, "VariantId"), variant)
                    && Field(spatial, "viewerFrame") is BitmapSource bitmap && Prop(viewer, "HasPainted") is true
                    && Field(viewer, "attachment") is { } attachment && ReferenceEquals(bitmap, Prop(attachment, "PaintedBitmap")))
                    return (source, bitmap, (string)Prop(identity, "ProfileSha256")!);
                await Task.Delay(80);
            }
            throw new TimeoutException("The exact native-resolution film frame did not paint. " + ((TextBlock)Field(spatial, "status")!).Text);
        }

        static string HashDisplay(BitmapSource bitmap)
        {
            if (bitmap.Format != PixelFormats.Bgra32)
                throw new InvalidOperationException("Unexpected format in the actual Viewer display bitmap.");
            const int rows = 64;
            var stride = checked(bitmap.PixelWidth * 4);
            var strip = new byte[checked(stride * rows)];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (var y = 0; y < bitmap.PixelHeight; y += rows)
            {
                var height = Math.Min(rows, bitmap.PixelHeight - y);
                bitmap.CopyPixels(new Int32Rect(0, y, bitmap.PixelWidth, height), strip, stride, 0);
                hash.AppendData(strip, 0, height * stride);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }
}
