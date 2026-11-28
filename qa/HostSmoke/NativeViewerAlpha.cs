using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

public static partial class StartupHook
{
    private static async Task TestNativeViewerAlpha(Assembly assembly, object panel, object spatial, object window, string fixture)
    {
        using var definition = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixture, "reference.json")));
        var reference = definition.RootElement;
        var width = reference.GetProperty("width").GetInt32();
        var height = reference.GetProperty("height").GetInt32();
        var expected = reference.GetProperty("alphaCodes").EnumerateArray().Select(code => code.GetInt32()).ToArray();
        Check(width == 192 && height == 128 && expected.SequenceEqual(new[] { 0, 16384, 40960, 65535 }),
            "the native alpha originals have the defined 16-bit transparency bands");
        var frames = new List<object>();
        foreach (var name in new[] { "Alpha16.tif", "Alpha16.png" })
        {
            var image = Path.Combine(fixture, name);
            var originalHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(image)));
            Check(string.Equals(originalHash, reference.GetProperty("sha256").GetProperty(name).GetString(), StringComparison.OrdinalIgnoreCase),
                $"{name} matches the generated alpha original");
            await TestCalibratedChart(assembly, panel, spatial, window, image, async () =>
            {
                var target = assembly.GetType("HostProfile", true)!.GetMethod("CaptureTarget", Flags)!.Invoke(null, new[] { window })!;
                var capture = assembly.GetType("HostImageSource", true)!.GetMethod("Capture", Flags)!;
                var srgb = Enum.Parse(assembly.GetType("PreviewInputSpace", true)!, "Srgb");
                var snapshot = capture.Invoke(null, new[] { window, target, srgb, false })!;
                var frame = (await Task.Run(() => Call(snapshot, "RenderNativePreview", CancellationToken.None)))!;
                var nativeSamples = AlphaSamples(frame);
                var format = Prop(Prop(frame, "Description")!, "NativeFormat")!.ToString();
                var retained = nativeSamples.SequenceEqual(expected);
                Check(retained || nativeSamples.All(value => value == 65535),
                    $"{name} native bitmap is either the exact alpha ramp or an opaque flattened canvas");
                var painted = retained ? await VerifyViewerAlpha(nativeSamples) : null;
                Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(image))) == originalHash,
                    $"{name} is unchanged after native development");
                frames.Add(new { File = name, SourceAlphaCodes = expected, NativeAlphaCodes = nativeSamples,
                    Format = format, NativeAlphaPreserved = retained, PaintedAlphaCodes = painted, OriginalSha256 = originalHash });
            });
        }
        File.WriteAllText(Path.Combine(folder, "native-viewer-alpha.json"),
            JsonSerializer.Serialize(frames, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, "first.passed"), $"PASS {checks} native original alpha assertions");

        int SampleX(int band) => (2 * band + 1) * width / (2 * expected.Length);

        int[] AlphaSamples(object frame)
        {
            Check(Prop(frame, "Width") is int w && w == width && Prop(frame, "Height") is int h && h == height
                && Prop(frame, "BitDepth") is 16, "Capture One develops the full chart at 16-bit precision");
            var bytes = (byte[])Prop(frame, "FloatBytes")!;
            return Enumerable.Range(0, expected.Length).Select(band => (int)MathF.Round(65535 *
                BitConverter.ToSingle(bytes, ((height / 2 * width + SampleX(band)) * 4 + 3) * sizeof(float)))).ToArray();
        }

        async Task<int[]> VerifyViewerAlpha(int[] nativeSamples)
        {
            var preview = (ComboBox)Field(spatial, "previewSize")!;
            preview.SelectedItem = preview.ItemsSource.Cast<object>().Single(item => Prop(item, "Id") is "native");
            var scale = ((IDictionary)Field(spatial, "values")!)["enlarger-scale"]!;
            scale.GetType().GetProperty("Value", Flags)!.SetValue(scale, 1.4);
            var strength = Field(panel, "strength")!;
            strength.GetType().GetProperty("Value", Flags)!.SetValue(strength, 100d);
            ((CheckBox)Field(panel, "enableSpektraFilm")!).IsChecked = true;
            Call(spatial, "SetEnabled", true);
            var viewer = Field(spatial, "viewer")!;
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(16))
            {
                if (Field(spatial, "frameCurrent") is true && Prop(viewer, "HasPainted") is true
                    && Field(spatial, "viewerFrame") is BitmapSource bitmap && bitmap.PixelWidth == width && bitmap.PixelHeight == height)
                {
                    var row = new byte[width * 4];
                    bitmap.CopyPixels(new Int32Rect(0, height / 2, width, 1), row, row.Length, 0);
                    var alpha = Enumerable.Range(0, nativeSamples.Length).Select(band => (int)row[4 * SampleX(band) + 3]).ToArray();
                    Check(alpha.SequenceEqual(nativeSamples.Select(code => (int)MathF.Round(255f * code / 65535))),
                        "the actual enlarged film Viewer preserves the original canvas alpha bands");
                    return alpha;
                }
                await Task.Delay(50);
            }
            throw new InvalidOperationException("The translucent film preview did not paint.");
        }
    }
}
